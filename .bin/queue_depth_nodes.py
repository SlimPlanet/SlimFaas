"""Use the Raft recovery fixture's per-replica storage roots for durable Files runs."""
from pathlib import Path
import os
import runpy
import socket
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
Cluster = runpy.run_path(str(ROOT / ".bin/test-slimdata-raft-recovery.py"))["Cluster"]


def serve(output, binary, concurrency, generation):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    fixture = ROOT / "tests/SlimFaas.Tests/Local/chaos_function.py"
    receiver = subprocess.Popen([sys.executable, "-B", str(fixture), "--journal-directory", str(output / "receipts")],
        env=os.environ | dict(CHAOS_DEPTH="1", CHAOS_FUNCTION="chaos", PORT=str(port)))
    overrides = dict(SlimFaas__Local__FunctionName="chaos", SlimFaas__Local__FunctionPort=str(port),
                     SlimFaas__Local__NumberParallelRequest=concurrency, SlimFaas__Local__HttpPortBase="30121",
                     SlimFaas__Local__SlimDataPortBase="3362", SlimData__SnapshotIntervalEntries="500",
                     SlimData__SnapshotIntervalBytes="33554432")
    folder = output / f"nodes-{generation}"
    cluster = Cluster(folder)
    try:
        folder.mkdir()
        for i in range(3):
            root = output / "state/data" / f"volume-{i}"
            root.mkdir(parents=True, exist_ok=True)
            cluster.start(i, binary, overrides=overrides | {"SlimData__Directory": str(root)})
            print(f"[node/slimfaas-{i}] runtime pid={cluster.processes[i].pid}", flush=True)
        while receiver.poll() is None and all(proc.poll() is None for proc in cluster.processes.values()):
            time.sleep(.25)
        raise RuntimeError("Owned node or fixture exited unexpectedly")
    except KeyboardInterrupt:
        pass
    finally:
        try:
            # Request shutdown together while peers can still communicate.
            for proc in cluster.processes.values():
                if proc.poll() is None:
                    proc.terminate()
            cluster.close()
        finally:
            if receiver.poll() is None:
                receiver.terminate()
            receiver.wait(timeout=5)


if __name__ == "__main__":
    serve(Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3], sys.argv[4])
