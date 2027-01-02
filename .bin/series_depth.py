"""One serial, immutable depth series. Run from repository root with an unused output name."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import time

storage = runpy.run_path(".bin/queue_depth_storage.py")


def inputs(runtime, driver, worker):
    return [runtime, driver, worker, *sorted(Path(".bin").glob("queue_depth*.py")),
            Path(".bin/run-admission-backlog.py"), Path(".bin/test-slimdata-local-chaos.py"),
            Path("tests/SlimFaas.Tests/Local/chaos_function.py"), Path("slimfaas.local.yaml"),
            Path(__file__).resolve()]


def execute(root, name, runtime, driver, worker):
    mode = name.split("-")[-1][0]
    output = root / name
    if mode not in "ABCDE" or not name.replace("-", "").isalnum() or output.exists():
        raise ValueError(name)
    count = {"control": 1000, "quick": 10000, "pilot": 100000, "trace": 100000,
             "mixed": 1000000, "isolated": 1000000}[name.split("-")[0]]
    cmd = [sys.executable, "-B", ".bin/run-admission-backlog.py", "--depth", "--runtime", str(runtime),
           "--driver", str(driver), "--output", str(output), "--messages", str(count), "--payload-bytes",
           "128", "--timeout", "7200", "--concurrency", "32", "--snapshot-mode", mode]
    if "mixed" in name or name.startswith("control"):
        cmd += ["--traffic-worker", str(worker)]
    if name.startswith("control"):
        cmd.append("--metrics-control")
    manifest = root / (runtime.parent.name + ".freeze")
    hashes = {str(f): hashlib.sha256(f.read_bytes()).hexdigest() for f in inputs(runtime, driver, worker)}
    if hashes != json.loads(manifest.read_text()):
        raise RuntimeError("Frozen inputs changed")

    def mark(stage):
        free = storage["free"](Path.cwd())
        with (root / "checks").open("a") as out:
            print(name, stage, time.time(), free, file=out)
        return [free]

    def reclaim():
        # Retry deferred compression only for roles recorded by this controller.
        for marker in root.glob("*.deferred"):
            run = marker.with_suffix("")
            if run.is_dir() and not run.is_symlink() and (run / "groups.json").is_file():
                if storage["clean"](run, json.loads((run / "groups.json").read_text())):
                    marker.unlink()

    with (root / (name + ".log")).open("x") as log:
        (root / "phase").write_text(name)
        mark("before")
        storage["wait_for_start"](lambda: mark("start"), reclaim)
        try:
            subprocess.run(cmd, check=True, stdout=log, stderr=subprocess.STDOUT,
                           env=dict(os.environ, QUEUE_DEPTH_ARCHIVE="1"))
            if not json.loads((output / "status.json").read_text())["passed"]:
                raise RuntimeError(name)
        finally:
            if (output / "groups.json").is_file() and not (output / "sealed").exists():
                (root / (name + ".deferred")).touch()
            reclaim()
            print(name, mark("after")[0], flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("names", nargs="+", help="profile-...-B or profile-...-D1 etc")
    parser.add_argument("--freeze", action="store_true")
    args = parser.parse_args()
    base = args.root.resolve(strict=True)
    for role in args.names:
        key = role.split("-")[-1]
        binary = key.lower() if key in ("D1", "D32", "E2") else "base"
        paths = (base / binary / "SlimFaas", base / "driver/SlimFaas.Benchmarks.dll",
                 base / "worker/Fibonacci.dll")
        if args.freeze:
            with (base / (binary + ".freeze")).open("x") as target:
                json.dump({str(p): hashlib.sha256(p.read_bytes()).hexdigest() for p in inputs(*paths)}, target)
        else:
            execute(base, role, *paths)
