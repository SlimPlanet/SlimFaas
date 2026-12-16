#!/usr/bin/env python3
"""Run the shared features driver against three isolated local processes and a gated receipt journal."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import runpy
import shutil
import signal
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
CHAOS = runpy.run_path(str(ROOT / ".bin/test-slimdata-local-chaos.py"))
PORTS = [30121, 30122, 30123]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime", type=Path, required=True)
    parser.add_argument("--driver", type=Path, default=ROOT / "benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--mode", choices=["Strict", "StrictBatched", "Default"], default="Strict")
    parser.add_argument("--dlq", action="store_true")
    parser.add_argument("--deferred", action="store_true")
    parser.add_argument("--offload", action="store_true")
    parser.add_argument("--messages", default="1000")
    parser.add_argument("--concurrency", default="32")
    parser.add_argument("--timeout", default="300")
    args = parser.parse_args()

    # Match the HTTP feature driver's limits before creating files or starting processes.
    def bounded(name, value, maximum):
        try:
            number = int(value)
        except ValueError:
            parser.error(f"{name} must be an integer")
        if not 1 <= number <= maximum:
            parser.error(f"{name} must be between 1 and {maximum}")
        return number

    messages = bounded("--messages", args.messages, 50000)
    concurrency = bounded("--concurrency", args.concurrency, 1024)
    timeout = bounded("--timeout", args.timeout, 7200)
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    def record_status(passed):
        temporary = output / "status.tmp"
        temporary.write_text(json.dumps({"passed": passed}))
        temporary.replace(output / "status.json")

    record_status(False)
    (output / ".keep").touch()
    receipts = output / "receipts"
    receipts.mkdir()
    runtime = args.runtime.resolve(strict=True)
    driver = args.driver.resolve(strict=True)
    fixture = ROOT / "tests/SlimFaas.Tests/Local/chaos_function.py"
    manifest = output / "workload.yaml"
    annotations = {"SlimFaas/Function": "true", "SlimFaas/MinIdleReplicas": "1",
                   "SlimFaas/NumberParallelRequest": str(concurrency),
                   "SlimFaas/NumberParallelRequestPerPod": str(concurrency),
                   "SlimFaas/Configuration": json.dumps({"DefaultAsync": {
                       "HttpTimeout": 600, "TimeoutRetries": [1], "HttpStatusRetries": [500, 504],
                       "DeadLetterQueue": {"Enabled": args.dlq, "MaxAgeSeconds": 604800, "MaxLength": 100000}}})}
    if args.mode != "Default":
        annotations["SlimFaas/Admission"] = json.dumps({"Sync": {"Mode": args.mode}})
    environment = {"CHAOS_FUNCTION": "chaos", "CHAOS_RELEASE_FILE": str(output / "release")}
    if args.deferred:
        environment["CHAOS_CALLBACK_URL"] = "http://127.0.0.1:30120/async-function-callback/chaos"
    manifest.write_text(CHAOS["manifest_yaml"]({
        "schemaVersion": 1, "name": "backlog",
        "cluster": {"nodes": 3, "entrypointPort": 30120, "nodeHttpPortBase": PORTS[0],
                    "raftPortBase": 3362, "nodeLogLevel": "Error"},
        "processPorts": {"from": 6100, "to": 6199},
        "state": {"mode": "persistent", "directory": str(output / "state")},
        "functions": {"chaos": {"command": [sys.executable, str(fixture), "--journal-directory", str(receipts)],
                                "workingDirectory": str(ROOT), "environment": environment, "annotations": annotations}}
    }))
    env = os.environ.copy()
    # Avoid resetting the bytes-since-snapshot gauge between drain boundaries.
    env["SlimData__SnapshotIntervalEntries"] = "1000000"
    env["SlimData__SnapshotIntervalBytes"] = "1073741824"
    if args.offload:
        env["SlimFaas__AsyncBodyOffloadThresholdBytes"] = "1024"
    command = (["dotnet"] if runtime.suffix == ".dll" else []) + [str(runtime), "local", "up", "-f", str(manifest)]
    load = ["dotnet", str(driver), "features", "--scenario", "http-async", "--functions", "chaos",
            "--node-urls", ",".join(f"http://127.0.0.1:{port}" for port in PORTS), "--output", str(output),
            "--receipts", str(receipts), "--concurrency", str(concurrency), "--messages", str(messages),
            "--payload-bytes", "2048" if args.offload else "128", "--drain-timeout", str(timeout)]
    deadline = time.time() + timeout + 360
    def check(phase):
        (output / "heartbeat.json").write_text(json.dumps({"pid": os.getpid(), "phase": phase, "deadline": deadline}))
        if shutil.disk_usage(output).free < 20 * 1024**3 or time.time() > deadline:
            raise RuntimeError("Campaign disk or time boundary reached")
    (output / "inputs.json").write_text(json.dumps({"args": sys.argv, "command": command, "load": load,
        "hashes": {str(p): hashlib.sha256(p.read_bytes()).hexdigest() for p in (runtime, driver, fixture, manifest)}}))
    check("startup")
    with (output / "cluster.log").open("w") as log:
        process = subprocess.Popen(command, stdout=log, stderr=subprocess.STDOUT, start_new_session=True, env=env)
        try:
            def ready():
                if process.poll() is not None:
                    raise RuntimeError("Cluster exited during startup")
                return all(CHAOS["request"](port, "/ready", timeout=1)[0] == 200 for port in PORTS)
            CHAOS["wait_until"]("three nodes", ready, 60)
            for port in PORTS:
                if CHAOS["request"](port, "/function/chaos/health", timeout=35)[0] != 200:
                    raise RuntimeError("Worker is not ready")
            with subprocess.Popen(load) as client:
                try:
                    while client.poll() is None:
                        check("drain" if (output / "release").exists() else "fill")
                        time.sleep(.5)
                finally:
                    if client.poll() is None:
                        client.terminate()
            if client.returncode != 0:
                check("incomplete")
                return client.returncode
        finally:
            if process.poll() is None:
                process.send_signal(signal.SIGINT)
                process.wait(timeout=45)
    results = output / "feature-results.json"
    if not results.is_file() or json.loads(results.read_text()).get("Integrity") is not True:
        check("incomplete")
        return 1
    check("complete")
    record_status(True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
