"""Re-use the standard gate, driver and fixture across repeated fills of a single cluster."""

import os
import time
import subprocess
import runpy
import signal
import json
import hashlib
import sys
import shutil
from pathlib import Path
from types import SimpleNamespace

ROOT = Path.cwd()
root = Path(os.environ["R"])
output = root / sys.argv[1]
output.mkdir()
(output / ".keep").touch()
runtime = Path(os.environ.get("RUNTIME", root / "final/SlimFaas"))
driver = Path(os.environ["D"])
entry = runpy.run_path(".bin/run-admission-backlog.py")
CHAOS = entry["CHAOS"]
PORTS = entry["PORTS"]
runpy.run_path(".bin/run-platform-workload.py")["ensure_ports_free"](
    [30120, *PORTS, 30131, 30132, 30133, 3362, 3363, 3364, *range(6100, 6200)]
)
concurrency = 32
args = SimpleNamespace(mode="Strict", deferred=False, dlq=False, offload=False)
receipts = output / "current/receipts"


def select(index, n):
    d = output / f"run-{index:02}-{n}"
    d.mkdir()
    (d / "receipts").mkdir()
    (output / "next").symlink_to(d, target_is_directory=True)
    (output / "next").replace(output / "current")
    return d


linux = sys.platform == "linux"
depths = [1000, 5500, 10000] * (1 if linux else 10)
case = select(1, depths[0])
fixture = ROOT / "tests/SlimFaas.Tests/Local/chaos_function.py"
manifest = output / "workload.yaml"
annotations = {
    "SlimFaas/Function": "true",
    "SlimFaas/MinIdleReplicas": "1",
    "SlimFaas/NumberParallelRequest": str(concurrency),
    "SlimFaas/NumberParallelRequestPerPod": str(concurrency),
    "SlimFaas/Configuration": json.dumps(
        {
            "DefaultAsync": {
                "HttpTimeout": 600,
                "TimeoutRetries": [1],
                "HttpStatusRetries": [500, 504],
                "DeadLetterQueue": {
                    "Enabled": args.dlq,
                    "MaxAgeSeconds": 604800,
                    "MaxLength": 100000,
                },
            }
        }
    ),
}
if args.mode != "Default":
    annotations["SlimFaas/Admission"] = json.dumps({"Sync": {"Mode": args.mode}})
environment = {"CHAOS_FUNCTION": "chaos", "CHAOS_RELEASE_FILE": str(output / "current/release")}
if args.deferred:
    environment["CHAOS_CALLBACK_URL"] = "http://127.0.0.1:30120/async-function-callback/chaos"
manifest.write_text(
    CHAOS["manifest_yaml"](
        {
            "schemaVersion": 1,
            "name": "backlog",
            "cluster": {
                "nodes": 3,
                "entrypointPort": 30120,
                "nodeHttpPortBase": PORTS[0],
                "raftPortBase": 3362,
                "nodeLogLevel": "Warning",
            },
            "processPorts": {"from": 6100, "to": 6199},
            "state": {"mode": "persistent", "directory": str(output / "state")},
            "functions": {
                "chaos": {
                    "command": [sys.executable, str(fixture), "--journal-directory", str(receipts)],
                    "workingDirectory": str(ROOT),
                    "environment": environment,
                    "annotations": annotations,
                }
            },
        }
    )
)
env = os.environ.copy()
# Avoid resetting the bytes-since-snapshot gauge between drain boundaries.
if args.offload:
    env["SlimFaas__AsyncBodyOffloadThresholdBytes"] = "1024"
command = (["dotnet"] if runtime.suffix == ".dll" else []) + [
    str(runtime),
    "local",
    "up",
    "-f",
    str(manifest),
]


def sample(index, n, phase):
    nodes = []
    for port in PORTS:
        code, _, data = CHAOS["request"](port, "/metrics", timeout=4)
        assert code == 200
        keys = (
            "system_runtime_dotnet_gc_",
            "slimdata_state_",
            "slimdata_process_",
            "slimdata_wal_",
            "slimdata_snapshot_",
            "slimdata_raft_last_log_index ",
            "process_start_time_seconds ",
            "process_working_set_bytes ",
            "slimdata_command_batch_raft_total ",
            "process_cpu_seconds_total ",
        )
        nodes.append(
            {
                k: float(v)
                for line in data.decode().splitlines()
                if line.startswith(keys)
                for k, v, *_ in [line.split()]
            }
        )
    print(
        json.dumps(
            dict(
                time=time.time(),
                index=index,
                target=n,
                phase=phase,
                nodes=nodes,
                container_rss=int(Path("/sys/fs/cgroup/memory.current").read_text())
                if linux
                else None,
            )
        ),
        file=stats,
        flush=True,
    )
    if shutil.disk_usage(root).free < 24 * 2**30 or cluster.poll() is not None:
        raise RuntimeError("Cluster or storage boundary")
    return [a["slimdata_state_queue_items"] for a in nodes]


def idle(index, n, phase, seconds):
    for i in range(seconds):
        sample(index, n, phase)
        time.sleep(1)
    assert sample(index, n, phase) == [0] * 3


with (output / "supervisor-0.log").open("x") as out, (output / "samples.jsonl").open("x") as stats:
    cluster = subprocess.Popen(
        command, env=env, stdout=out, stderr=subprocess.STDOUT, start_new_session=True
    )
    try:
        CHAOS["wait_until"](
            "gateways",
            lambda: all(CHAOS["request"](p, "/ready", timeout=1)[0] == 200 for p in PORTS),
            60,
        )
        for p in PORTS:
            assert CHAOS["request"](p, "/function/chaos/health", timeout=35)[0] == 200

        def capture(idx):
            if linux:
                return
            fixture = SimpleNamespace(generation=1, output=output)
            processes = [CHAOS["Campaign"].node_pid(fixture, i) for i in range(3)]
            assert all(os.getpgid(p) == cluster.pid for p in processes)
            for i, pid in enumerate(processes):
                with (output / f"vmmap-{idx:02}-{i}.txt").open("x") as out:
                    subprocess.run(
                        ["vmmap", "-summary", str(pid)],
                        stdout=out,
                        stderr=subprocess.STDOUT,
                        timeout=30,
                    )

        idle(0, 0, "idle", 60)
        capture(0)
        for index, n in enumerate(depths, 1):
            if index > 1:
                case = select(index, n)
            load = (["dotnet"] if driver.suffix == ".dll" else []) + [
                str(driver),
                "features",
                "--scenario",
                "http-async",
                "--functions",
                "chaos",
                "--node-urls",
                ",".join(f"http://127.0.0.1:{port}" for port in PORTS),
                "--output",
                str(case),
                "--receipts",
                str(case / "receipts"),
                "--concurrency",
                "32",
                "--messages",
                str(n),
                "--payload-bytes",
                "128",
                "--drain-timeout",
                "300",
                "--repetition",
                str(index),
            ]
            (case / "inputs.json").write_text(
                json.dumps(
                    dict(
                        command=command,
                        load=load,
                        identities={
                            str(p): hashlib.sha256(p.read_bytes()).hexdigest()
                            for p in (manifest, runtime, driver, fixture, Path(__file__))
                        },
                    )
                )
            )
            print("start", case.name, time.time(), flush=True)
            deadline = time.time() + 540
            with (case / "driver.log").open("x") as log:
                client = subprocess.Popen(load, stdout=log, stderr=subprocess.STDOUT)
                try:
                    while client.poll() is None:
                        assert time.time() < deadline
                        sample(index, n, "drain" if (case / "release").exists() else "fill")
                        time.sleep(0.5)
                    assert client.returncode == 0
                finally:
                    if client.poll() is None:
                        client.terminate()
                        client.wait(timeout=15)
            assert json.loads((case / "feature-results.json").read_bytes())["Integrity"]
            idle(index, n, "cooldown", 60)
            if index in (3, 15, 30):
                capture(index)
            print("complete", case.name, time.time(), flush=True)
    finally:
        if cluster.poll() is None:
            cluster.send_signal(signal.SIGINT)
            cluster.wait(timeout=45)
(output / "current").rename(root / (output.name + "-current"))
(output / "status.json").write_text('{"passed":true}')
