"""Read back one opaque value on all three nodes across a clean restart."""
import hashlib
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
import time
import urllib.error


def verify(request, value, cycle):
    start = time.monotonic()
    for port in range(30020, 30024):
        while True:
            try:
                _, data = request("/data/sets/refill-check", base_url=f"http://127.0.0.1:{port}")
            except urllib.error.HTTPError as error:
                print(cycle, port, "retry", time.monotonic() - start, error.code, flush=True)
                error.close()
                if error.code != 404 or time.monotonic() - start >= 15:
                    raise
                time.sleep(0.05)
                continue
            if data != value:
                raise RuntimeError(f"Readback mismatch on {port}")
            print(cycle, port, "ok", time.monotonic() - start, hashlib.sha256(data).hexdigest(), flush=True)
            break


def main(work, role, geometry):
    if role not in ("final", "guard") or geometry not in ("default", "32"):
        raise ValueError("Choose final or guard and default or 32")
    if Path("artifacts/platform-measurement.json").exists():
        raise RuntimeError("Another measurement owns this host")
    demo = runpy.run_path(".bin/test-native-local.py")
    request = demo["request"]
    exe = work / role / "SlimFaas"
    worker = work / "worker/Fibonacci.dll"
    if not exe.is_file() or not worker.is_file():
        raise FileNotFoundError("Prepare both the native runtime and Fibonacci first")
    dest = work / f"restart-{role}-{geometry}"
    dest.mkdir()
    (dest / ".keep").touch()
    state = dest / "state"
    if geometry == "32":
        runpy.run_path(".bin/run-platform-workload.py")["prepare_fresh_wal"](state, 32768)
    overlay = dest / "overlay.yaml"
    overlay.write_text(
        "state:\n  mode: persistent\n  directory: " + json.dumps(str(state)) + "\nfunctions:\n"
        + "".join(f"  fibonacci{i}:\n    command: " + json.dumps(["dotnet", str(worker)]) + "\n"
                  for i in range(1, 5)))
    args = ["-f", "slimfaas.local.yaml", "-f", overlay]
    subprocess.run([exe, "local", "validate", *args], check=True)
    value = os.urandom(99527)
    print("input", hashlib.sha256(value).hexdigest(), flush=True)
    for cycle in range(2):
        if any(demo["node_is_ready"](port) for port in range(30020, 30024)):
            raise RuntimeError("A local cluster is already running")
        with demo["running_cluster"]([exe, "local", "up", *args], Path.cwd(), dest / f"local-{cycle}.log"):
            if len(json.loads(request("/status-functions")[1])) != 4:
                raise RuntimeError("Unexpected function list")
            if request("/function/fibonacci1/hello/local")[1] != b"Hello local!":
                raise RuntimeError("Synchronous invocation failed")
            if cycle == 0:
                if request("/data/sets/refill-check", "POST", value)[0] != 200:
                    raise RuntimeError("Data write failed")
                if request("/async-function/fibonacci1/compute", "POST", {"iterations": 1})[0] != 202:
                    raise RuntimeError("Queue write failed")
            verify(request, value, cycle)
        wals = list((state / "data").glob("*/wal"))
        markers = list((state / "data").glob("*/wal/slimdata-chunk-size"))
        expected = ["32768"] * 3 if geometry == "32" else []
        if len(wals) != 3 or [p.read_text() for p in markers] != expected:
            raise RuntimeError("Unexpected WAL state")


if __name__ == "__main__":
    main(Path(os.environ["W"]).resolve(), *sys.argv[1:])
