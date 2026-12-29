"""Run from the root of the candidate checkout with prepared runtimes and worker."""

import json
import os
from pathlib import Path
import runpy
import shutil
import signal
import subprocess
import sys
import time
from types import SimpleNamespace

activity = runpy.run_path(".bin/run-activity-comparison.py")
platform = runpy.run_path(".bin/run-platform-workload.py")
local = activity["CHAOS"]
ports = activity["PORTS"]
root = Path(os.environ["R"])
driver = Path(os.environ["D"])
worker = root / "worker/Fibonacci.dll"
targets = {name: (root / (name + ".commit")).read_text().strip() for name in ("ref", "final")}
base = Path("slimfaas.local.yaml").read_text().split("  fibonacci2:", 1)[1]
policy = json.JSONDecoder().raw_decode(base.split("SlimFaas/Admission: |", 1)[1].lstrip())[0]
policy["Shared"]["Rules"] = [r for r in policy["Shared"]["Rules"] if "Query" in r]
policy["Sync"]["MaxPendingPerGateway"] = 512


def execute(run, role, mode, repetition):
    if shutil.disk_usage(root).free < 24 * 1024**3:
        raise RuntimeError("Disk hold")
    platform["ensure_ports_free"](
        [30120, *ports, 30131, 30132, 30133, 3362, 3363, 3364, *range(6100, 6200)]
    )
    run.mkdir()
    (run / ".keep").touch()
    print(run.name, time.time(), flush=True)
    (run / "status.json").write_text('{"passed":false}')
    spec = run / "base.yaml"
    spec.write_text(activity["manifest"](worker, run, 1))
    settings = {
        "SlimFaas/MinIdleReplicas": "3",
        "SlimFaas/MinActiveReplicas": "3",
        "SlimFaas/NumberParallelRequest": "30",
        "SlimFaas/NumberParallelRequestPerPod": "10",
        "prometheus.io/path": "/metrics",
        "prometheus.io/port": "{port}",
        "prometheus.io/scrape": "true",
    }
    if mode != "Default":
        policy["Sync"]["Mode"] = "Local" if mode == "Metrics" else mode
        policy["Async"] = {"UseMetrics": mode == "Metrics"}
        settings["SlimFaas/Admission"] = json.dumps(policy)
    overlay = run / "replicas.yaml"
    overlay.write_text(
        local["manifest_yaml"]({"functions": {"fibonacci2": {"annotations": settings}}})
    )
    runtime = root / role / "SlimFaas"
    launch = [str(runtime), "local", "up", "-f", str(spec), "-f", str(overlay)]
    command = [
        "dotnet",
        str(driver),
        "admission",
        "--scenario",
        "mixed",
        "--mode",
        "Local" if mode == "Metrics" else mode,
        "--node-urls",
        ",".join(f"http://127.0.0.1:{port}" for port in ports),
        "--concurrency",
        "32",
        "--distribution",
        "balanced",
        "--stream-delay-ms",
        "50",
        "--warmup-messages",
        "2400" if mode == "Local" else "400",
        "--messages",
        "60000" if mode == "Local" else "12000",
        "--build",
        targets[role],
        "--repetition",
        str(repetition),
        "--receipts",
        str(run / "receipts"),
        "--output",
        str(run),
    ]
    inputs = dict(
        launch=launch,
        command=command,
        started=time.time(),
        source_commit=targets[role],
        sha256={
            str(p): platform["digest"](p)
            for p in (runtime, worker, driver, spec, overlay, Path(__file__))
        },
    )
    (run / "inputs.json").write_text(json.dumps(inputs, indent=2))
    with (run / "supervisor-0.log").open("w") as log, (run / "driver.log").open("w") as output:
        cluster = subprocess.Popen(
            launch, start_new_session=True, stdout=log, stderr=subprocess.STDOUT
        )
        try:

            def ready():
                if cluster.poll() is not None:
                    raise RuntimeError(f"Local supervisor exited in {run}")
                return all(local["request"](p, "/ready", timeout=1)[0] == 200 for p in ports)

            local["wait_until"]("gateways", ready, 45)
            for p in ports:
                local["wait_until"](
                    "three workers",
                    lambda: (
                        json.loads(local["request"](p, "/status-function/fibonacci2")[2])[
                            "NumberReady"
                        ]
                        == 3
                    ),
                    45,
                )
                local["wait_until"](
                    "warm gateway",
                    lambda: (
                        local["request"](p, "/function/fibonacci2/hello/admission", timeout=15)[0]
                        == 200
                    ),
                    45,
                )
            fixture = SimpleNamespace(generation=1, output=run)
            pids = [local["Campaign"].node_pid(fixture, i) for i in range(3)]
            if any(os.getpgid(p) != cluster.pid for p in pids):
                raise RuntimeError("Unexpected supervisor")
            (run / "identity.txt").write_bytes(
                subprocess.check_output(
                    ["ps", "-o", "pid,uid,lstart,command", "-p", ",".join(map(str, pids))]
                )
            )
            for phase in ("before", "after"):
                for p in ports:
                    code, _, data = local["request"](p, "/metrics")
                    if code != 200:
                        raise RuntimeError("Missing metrics")
                    (run / f"{phase}-{p}.prom").write_bytes(data)
                if phase == "before":
                    driver_code = subprocess.run(
                        command, stdout=output, stderr=subprocess.STDOUT, timeout=340
                    ).returncode
        finally:
            if cluster.poll() is None:
                cluster.send_signal(signal.SIGINT)
                cluster.wait(timeout=45)
    (run / "driver.exit").write_text(str(driver_code))
    row = json.loads((run / "admission.json").read_text())
    if driver_code or row["Failures"] or row["Integrity"] is not True:
        print("FAILED", run.name, driver_code, row["Failures"], flush=True)
        return
    print(
        run.name,
        row["RequestsPerSecond"],
        row["P99Ms"],
        row["TtfbP99Ms"],
        row["Integrity"],
        flush=True,
    )
    (run / "status.json").write_text(json.dumps(dict(passed=True, finished=time.time())))


campaign = root / sys.argv[1]
campaign.mkdir()
(campaign / "parameters.json").write_text(
    json.dumps(dict(arguments=dict(repetitions=2), source_commits=targets))
)
for mode in sys.argv[2:]:
    for ordinal, (role, rep) in enumerate([("ref", 1), ("final", 1), ("final", 2), ("ref", 2)], 1):
        execute(campaign / f"{mode}-{ordinal}-{role}", role, mode, rep)

if not all(json.loads(p.read_bytes())["passed"] for p in campaign.glob("*/status.json")):
    sys.exit(1)
