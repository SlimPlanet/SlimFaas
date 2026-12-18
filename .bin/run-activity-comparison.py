#!/usr/bin/env python3
"""Exercise the isolated activity experiment with the standard Local supervisor and admission driver."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import runpy
import shutil
import signal
import subprocess
import time

ROOT = Path(__file__).resolve().parents[1]
CHAOS = runpy.run_path(str(ROOT / ".bin/test-slimdata-local-chaos.py"))
PORTS = (30121, 30122, 30123)


def manifest(worker, run, functions):
    def function(active):
        return {"command": ["dotnet", str(worker)], "workingDirectory": str(worker.parent),
                "environment": {"SlimFaas__BaseUrl": "http://127.0.0.1:30120", "AdmissionTour": "true",
                                "SlimFaas__FunctionName": "fibonacci2",
                                "Fibonacci__ReceiptDirectory": str(run / "receipts"),
                                "Logging__LogLevel__Default": "Warning"},
                "annotations": {"SlimFaas/Function": "true", "SlimFaas/MinIdleReplicas": "1" if active else "0",
                                "SlimFaas/NumberParallelRequest": "2", "SlimFaas/NumberParallelRequestPerPod": "2"}}

    return CHAOS["manifest_yaml"]({
        "schemaVersion": 1, "name": "activity",
        "cluster": {"nodes": 3, "entrypointPort": 30120, "nodeHttpPortBase": PORTS[0],
                    "nodeH2cPortBase": 30131, "raftPortBase": 3362, "nodeLogLevel": "Warning"},
        "processPorts": {"from": 6100, "to": 7100},
        "state": {"mode": "persistent", "directory": str(run / "state")},
        "functions": {"fibonacci2": function(True), **{f"idle-{i}": function(False) for i in range(1, functions)}}})


def counters(data):
    return {key: float(value) for line in data.decode().splitlines()
            if line.startswith(("slimfaas_activity_", "slimfaas_admission_peer_"))
            for key, value in [line.rsplit(" ", 1)] if "{" not in key}


def scrape(port, target, variant, functions):
    # The barrier and key updates can straddle a Prometheus scrape. Retry
    # only a single split observation, retaining the original for diagnosis.
    size = 1 if variant == "A" else functions
    for attempt in range(5):
        status, _, data = CHAOS["request"](port, "/metrics")
        if status != 200:
            raise RuntimeError(f"Missing metrics on {port}")
        values = counters(data)
        difference = values["slimfaas_activity_keys"] - size * values["slimfaas_activity_read_barrier_count"]
        if difference == 0:
            target.write_bytes(data)
            return
        target.with_suffix(f".split-{attempt}.prom").write_bytes(data)
        if abs(difference) != size:
            break
        time.sleep(0.025)
    raise RuntimeError(f"Unpaired activity counters on {port}, difference {difference}")


def validate(before, after, variant, functions):
    if len(before) != len(PORTS) or len(after) != len(PORTS):
        raise RuntimeError("Activity comparison requires all three gateways")
    followers = 0
    for start, end in zip(before, after, strict=True):
        barriers = end["slimfaas_activity_read_barrier_count"] - start["slimfaas_activity_read_barrier_count"]
        keys = end["slimfaas_activity_keys"] - start["slimfaas_activity_keys"]
        if barriers <= 0 or keys != barriers * (1 if variant == "A" else functions):
            raise RuntimeError(f"Unexpected activity measurements: {keys} keys and {barriers} barriers")
        advancing = end.get("slimfaas_activity_duplex_pages", 0) > start.get("slimfaas_activity_duplex_pages", 0)
        if advancing:
            followers += 1
        for counter in ("slimfaas_activity_duplex_failures", "slimfaas_activity_post_fallbacks"):
            if (advancing and counter not in start) or end.get(counter) != start.get(counter):
                raise RuntimeError(f"Missing or changed {counter} during the measurement")
        if end.get("slimfaas_activity_duplex_streams", 0) != start.get("slimfaas_activity_duplex_streams", 0):
            raise RuntimeError("The follower reconnected during the measurement")
    if followers != (2 if variant in "CD" else 0):
        raise RuntimeError(f"Unexpected number of duplex followers: {followers}")


def execute(args, run, variant, functions, repetition):
    run.mkdir()
    (run / ".keep").touch()
    deadline = time.time() + 420

    def check(phase):
        free = shutil.disk_usage(run).free
        (run / "heartbeat.json").write_text(json.dumps(dict(owner=os.getpid(), phase=phase, deadline=deadline,
                                                           utc=time.time(), free=free)))
        if free < 20.25 * 1024**3 or time.time() > deadline:
            raise RuntimeError("Activity comparison disk or time boundary reached")

    check("startup")
    spec = run / "activity.yaml"
    spec.write_text(manifest(args.worker, run, functions))
    env = {"ACTIVITY_PROBE": variant, "SlimData__SnapshotIntervalEntries": "1000000",
           "SlimData__SnapshotIntervalBytes": "1073741824"}
    runtime = [str(args.runtime), "local", "up", "-f", str(spec)]
    load = ["dotnet", str(args.driver), "admission", "--scenario", "mixed", "--mode", "Default",
            "--build", f"{variant}-{functions}", "--repetition", str(repetition),
            "--node-urls", ",".join(f"http://127.0.0.1:{port}" for port in PORTS),
            "--concurrency", "256", "--messages", "240", "--requests-per-second", "80",
            "--stream-delay-ms", "3000", "--receipts", str(run / "receipts"), "--output", str(run)]
    (run / "inputs.json").write_text(json.dumps(dict(runtime=runtime, load=load, env=env, hashes={
        str(p): hashlib.sha256(p.read_bytes()).hexdigest() for p in (args.runtime, args.driver, args.worker, spec, Path(__file__))})))
    (run / "status.json").write_text('{"passed":false}')
    print(run.name, time.ctime(), flush=True)
    with (run / "supervisor-0.log").open("w") as log, (run / "driver.log").open("w") as output:
        cluster = subprocess.Popen(runtime, start_new_session=True, env=os.environ | env, stdout=log, stderr=subprocess.STDOUT)
        try:
            def ready():
                if cluster.poll() is not None:
                    raise RuntimeError(f"Local startup failed in {run}")
                return all(CHAOS["request"](p, "/ready", timeout=1)[0] == 200 for p in PORTS)

            CHAOS["wait_until"]("three gateways", ready, 45)
            for port in PORTS:
                CHAOS["wait_until"]("worker", lambda: CHAOS["request"](
                    port, "/function/fibonacci2/hello/activity", timeout=10)[0] == 200, 30)

            def active():
                nodes = [counters(CHAOS["request"](p, "/metrics")[2]) for p in PORTS]
                return (all(n.get("slimfaas_activity_keys", 0) >= 5 * functions for n in nodes) and
                        (variant in "AB" or sum(n.get("slimfaas_activity_duplex_pages", 0) >= 3 for n in nodes) == 2))

            CHAOS["wait_until"]("activity synchronization", active, 40)
            time.sleep(2)
            for phase in ("idle", "before", "after"):
                check(phase)
                for port in PORTS:
                    scrape(port, run / f"{phase}-{port}.prom", variant, functions)
                if phase == "idle":
                    time.sleep(5)
                if phase != "before":
                    continue
                with subprocess.Popen(load, stdout=output, stderr=subprocess.STDOUT) as driver:
                    try:
                        while driver.poll() is None:
                            check("load and drain")
                            time.sleep(1)
                    finally:
                        if driver.poll() is None:
                            driver.terminate()
                    if driver.returncode:
                        raise RuntimeError(f"Failed workload in {run}")
        finally:
            if cluster.poll() is None:
                cluster.send_signal(signal.SIGINT)
                cluster.wait(timeout=45)

    def read(phase):
        return [counters((run / f"{phase}-{port}.prom").read_bytes()) for port in PORTS]

    validate(read("idle"), read("before"), variant, functions)
    validate(read("before"), read("after"), variant, functions)
    result = json.loads((run / "admission.json").read_text())
    if result["Failures"] or result["Integrity"] is not True:
        raise RuntimeError(f"Unverified delivery in {run}")
    check("complete")
    (run / "status.json").write_text('{"passed":true}')
    print(round(result["RequestsPerSecond"], 2), round(result["TtfbP99Ms"], 2), result["Integrity"], flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime", type=Path, required=True)
    parser.add_argument("--worker", type=Path, required=True)
    parser.add_argument("--driver", type=Path, default=ROOT / "benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--sequence", default="ABCDDCBA")
    parser.add_argument("--functions", type=int, nargs="+", default=[1, 100])
    args = parser.parse_args()
    if not args.sequence or set(args.sequence) - set("ABCD") or any(n < 1 or n > 1000 for n in args.functions):
        parser.error("Expected variants A–D and 1–1000 functions")
    args.runtime, args.worker, args.driver = (p.resolve(strict=True) for p in (args.runtime, args.worker, args.driver))
    root = args.output.resolve()
    root.mkdir(parents=True, exist_ok=False)
    (root / ".keep").touch()
    (root / "parameters.json").write_text(json.dumps({"arguments": {
        "repetitions": max(args.sequence.count(v) for v in args.sequence)}}))
    for count in args.functions:
        for index, variant in enumerate(args.sequence, 1):
            execute(args, root / f"{count:04}-{index:02}-{variant}", variant, count, args.sequence[:index].count(variant))


if __name__ == "__main__":
    main()
