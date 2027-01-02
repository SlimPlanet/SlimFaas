"""Start three real local nodes, each with a separate newly created Files storage root."""
import hashlib
import json
import os
from pathlib import Path
import random
import runpy
import subprocess
import sys
import time
import uuid

chaos = runpy.run_path(".bin/test-slimdata-local-chaos.py")
raft = runpy.run_path(".bin/test-slimdata-raft-recovery.py")


def run(directory, binary, copies):
    if copies not in (0, 1, 2):
        raise ValueError("Invalid copy count")
    directory.mkdir()
    cluster = raft["Cluster"](directory)
    receipts = directory / "receipts"
    port = 3399
    for p in (port, *range(32021, 32024), *range(3382, 3385)):
        import socket
        with socket.socket() as sock:
            if sock.connect_ex(("127.0.0.1", p)) == 0:
                raise RuntimeError(f"Existing listener on {p}")
    target = subprocess.Popen([sys.executable, "tests/SlimFaas.Tests/Local/chaos_function.py",
                               "--journal-directory", str(receipts)], env=os.environ | {"PORT": str(port)})
    os.environ.update(SlimFaas__Local__FunctionName="chaos", SlimFaas__Local__FunctionPort=str(port),
                      SlimFaas__Local__FunctionHost="127.0.0.1", SlimData__Files__RequiredDurableCopies=str(copies),
                      SlimData__Files__DurableWrites="true")
    try:
        for i in range(3):
            cluster.output = directory / f"volume{i}"
            cluster.output.mkdir()
            cluster.start(i, binary)
        cluster.ready()
        request = chaos["request"]
        chaos["wait_until"]("healthy", lambda: request(32021, "/function/chaos/health")[0] == 200, 30)
        def sampled():
            valid = True
            for i in range(3):
                raw = request(32021+i, "/metrics")[2].decode()
                (directory / f"ready-{i}.prom").write_text(raw)
                if os.environ.get("SlimFaas__AsyncAdmission__MaxFileBytes"):
                    samples = [float(line.split()[-1]) for line in raw.splitlines()
                               if line.startswith("slimfaas_async_admission_view_age_seconds{")]
                    valid &= len(samples) >= 2 and all(0 <= s <= 5 for s in samples)
            return valid
        if "--wait-for-sample" in sys.argv:
            chaos["wait_until"]("first storage and consensus sample", sampled, 12)
        expected = {}
        payloads = [random.Random(398+i).randbytes(2097152) for i in range(12)]
        with (directory / "responses.jsonl").open("x") as log:
            for i, body in enumerate(payloads):
                key = uuid.uuid4().hex
                digest = hashlib.sha256(body).hexdigest()
                start = time.monotonic()
                status, headers, _ = request(32021+i%3, "/async-function/chaos/consume", "POST", body,
                    {"X-Chaos-Id": key, "X-Chaos-Sha256": digest, "Content-Type": "application/octet-stream"},
                    chunked=i >= 6, timeout=40)
                ident = headers.get("SlimFaas-Element-Id")
                print(json.dumps(dict(id=key, sha=digest, status=status, element=ident, size=len(body),
                                      elapsed_s=time.monotonic()-start)), file=log, flush=True)
                if status == 202 and ident:
                    expected[key] = (ident, digest)

        def completed():
            with next(receipts.glob("receipts-*.jsonl")).open() as stream:
                return [r for line in stream if line.endswith("\n") and (r := json.loads(line))["event"] == "completed"]

        if expected:
            chaos["wait_until"]("delivery", lambda: len(completed()) >= len(expected), 60)
            time.sleep(2)
        results = completed() if expected else []
        ids = {p.read_text().strip() for p in directory.glob("volume*/state/.slimfaas-files-storage-identity")}
        correct = sum(expected.get(r["id"]) == (r["element_id"], r["sha256"]) and r["bytes"] == 2097152 for r in results)
        passed = correct == len({r["id"] for r in results}) == len(results) == len(expected) == len(payloads)
        if copies:
            passed &= len(ids) == 3
        report = dict(copies=copies, accepted=len(expected), delivered=len(results), correct=correct,
                      storage_identities=len(ids), passed=passed)
        (directory / "report.json").write_text(json.dumps(report))
        print(report, flush=True)
        return 0 if passed else 1
    finally:
        cluster.close()
        target.terminate()
        target.wait(timeout=10)


if __name__ == "__main__":
    sys.exit(run(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve(), int(sys.argv[3])))
