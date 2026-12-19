#!/usr/bin/env python3
"""Exercise the source demo on three nodes, including a persistent restart."""
import argparse
import json
import os
import signal
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
from contextlib import contextmanager
from pathlib import Path

BASE_URL = "http://127.0.0.1:30020"


def request(route, method="GET", data=None, *, timeout=120, base_url=BASE_URL):
    headers = {}
    if isinstance(data, dict):
        data = json.dumps(data).encode()
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(base_url + route, data=data, method=method, headers=headers)
    with urllib.request.urlopen(req, timeout=timeout) as response:
        return response.status, response.read()


def node_is_ready(port):
    try:
        with urllib.request.urlopen(f"http://127.0.0.1:{port}/ready", timeout=2) as response:
            return response.status == 200 and response.read() == b"READY"
    except urllib.error.HTTPError as error:
        error.close()
    except (urllib.error.URLError, ConnectionError, TimeoutError):
        pass
    return False


def wait_for_ready(process):
    """Poll readiness only; mutations are never retried."""
    deadline = time.monotonic() + 180
    for port in (30020, 30021, 30022, 30023):
        while True:
            if process.poll() is not None:
                raise RuntimeError("Local supervisor exited during startup")
            if node_is_ready(port):
                break
            if time.monotonic() >= deadline:
                raise TimeoutError(f"Node at port {port} never became ready")
            time.sleep(.2)


def wait_for_job(job_id, timeout=120):
    deadline = time.monotonic() + timeout
    status = "not listed"
    while (remaining := deadline - time.monotonic()) > 0:
        try:
            jobs = json.loads(request("/job/fibonacci", timeout=remaining)[1])
        except urllib.error.HTTPError as error:
            if error.code != 503:
                raise
            error.close()
            status = "HTTP 503"
        else:
            job = next((item for item in jobs if item["Id"] == job_id), None)
            status = job["Status"] if job else "not listed"
            if status == "Succeeded":
                return
            if status == "Failed":
                raise RuntimeError(f"Smoke job failed: {job}")
        time.sleep(min(.2, max(0, deadline - time.monotonic())))
    raise TimeoutError(f"Smoke job {job_id} did not succeed. Last observation: {status}")


def check_http_protocols():
    # urllib uses HTTP/1.1. Inspect the negotiated versions on the internal hops.
    samples = {}
    for port in (30021, 30022, 30023):
        with urllib.request.urlopen(f"http://127.0.0.1:{port}/metrics", timeout=5) as response:
            for line in response:
                if line.startswith((b"slimfaas_application_http_requests_total{", b"slimfaas_slimdata_http_requests_total{")):
                    name, value = line.split()[:2]
                    samples[name] = samples.get(name, 0) + float(value)
    assert samples.get(b'slimfaas_application_http_requests_total{direction="outgoing",protocol="HTTP/2"}', 0) > 0, samples
    assert samples.get(b'slimfaas_slimdata_http_requests_total{operation="batch",protocol="HTTP/2"}', 0) > 0, samples
    assert samples.get(b'slimfaas_slimdata_http_requests_total{operation="raft",protocol="HTTP/1.1"}', 0) > 0, samples
    assert samples.get(b'slimfaas_slimdata_http_requests_total{operation="raft",protocol="HTTP/2"}', 0) == 0, samples


def wait_for_broadcast_replicas():
    # The first dispatcher freezes the target set. A single entrypoint read
    # can land on a gateway that discovered the second replica before its peers.
    deadline = time.monotonic() + 90
    while True:
        ready = {port: json.loads(request("/status-function/fibonacci3", timeout=10,
                                          base_url=f"http://127.0.0.1:{port}")[1])["NumberReady"]
                 for port in (30021, 30022, 30023)}
        if all(count == 2 for count in ready.values()):
            return
        if time.monotonic() >= deadline:
            raise TimeoutError(f"Expected two ready fibonacci3 replicas on each gateway. Last counts {ready}")
        time.sleep(.25)


def exercise_broadcast():
    def wait(route, ready):
        deadline = time.monotonic() + 90
        while time.monotonic() < deadline:
            value = json.loads(request(route, timeout=10)[1])
            if ready(value):
                return value
            time.sleep(.25)
        raise TimeoutError(f"{route} did not reach expected state. Last response {value}")

    status, _ = request("/wake-function/fibonacci3", "POST")
    assert status == 204, status
    wait_for_broadcast_replicas()
    for stream, mode in (("replica-check", "BroadcastAll"), ("agent-responses", "BroadcastAny")):
        wait(f"/data/streams/{stream}/functions/fibonacci3",
             lambda item: item["Active"] and item["DeliveryMode"] == mode)
        code, body = request(f"/publish-stream/{stream}/compute", "POST", {"iterations": 1})
        assert code == 202
        message = json.loads(body)["MessageId"]
        rows = wait(f"/data/streams/{stream}/messages/{message}/deliveries",
                    lambda page: len(page["Items"]) == 2 and
                    all(item["Outcome"] == "Acknowledged" for item in page["Items"]))["Items"]
        assert len({item["Replica"] for item in rows}) == 2, rows
        assert sum(item["State"] == "Acknowledged" for item in rows) >= (2 if mode == "BroadcastAll" else 1), rows


def exercise_cluster(first_start):
    assert len(json.loads(request("/status-functions")[1])) == 4
    assert b"<html" in request("/")[1].lower(), "Dashboard missing"
    assert request("/function/fibonacci1/hello/local")[1] == b"Hello local!"
    if first_start:
        # Exercise the replica's own application and SlimData sockets.
        with urllib.request.urlopen("http://127.0.0.1:3262/SlimData/protocol", timeout=5) as response:
            assert response.status == 200 and response.read().startswith(b"SLDC/")
        try:
            with urllib.request.urlopen("http://127.0.0.1:30021/SlimData/leader", timeout=5):
                raise AssertionError("SlimData leader discovery was served on the application listener")
        except urllib.error.HTTPError as error:
            with error:
                assert error.code == 404, error.code
        result = json.loads(request("/function/fibonacci1/fibonacci", "POST", {"Input": 10})[1])
        assert result["result"] == 55, result
        assert request("/data/sets/dotnet11-restart", "POST", b"persisted")[0] == 200
        job = json.loads(request("/job/fibonacci", "POST",
                                 {"Args": ["10"], "TtlSecondsAfterFinished": 60})[1])
        wait_for_job(job["Id"])
        check_http_protocols()
        exercise_broadcast()
    assert request("/data/sets/dotnet11-restart")[1] == b"persisted"


def stop_process(process):
    if process.poll() is not None:
        return
    process.send_signal(signal.CTRL_BREAK_EVENT if os.name == "nt" else signal.SIGTERM)
    try:
        process.wait(timeout=45)
    except subprocess.TimeoutExpired:
        if os.name == "nt":
            subprocess.run(["taskkill", "/PID", str(process.pid), "/T", "/F"], check=True)
        else:
            os.killpg(process.pid, signal.SIGKILL)
        process.wait(timeout=10)


@contextmanager
def running_cluster(command, root, log_path):
    with log_path.open("w", encoding="utf-8") as log:
        process = subprocess.Popen(command, cwd=root, stdout=log, stderr=subprocess.STDOUT,
                                   start_new_session=os.name != "nt",
                                   creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0)
        try:
            wait_for_ready(process)
            yield
        except BaseException:
            log.flush()
            print(log_path.read_text(encoding="utf-8", errors="replace")[-14000:])
            raise
        finally:
            stop_process(process)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime", type=Path, required=True)
    parser.add_argument("--output", type=Path, default=Path("artifacts/native-local"))
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    runtime = args.runtime.resolve()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    command = (["dotnet", str(runtime)] if runtime.suffix == ".dll" else [str(runtime)]) + ["local"]
    with tempfile.TemporaryDirectory(prefix="slimfaas-native-local-") as temporary:
        directory = Path(temporary)
        overlay = directory / "state.yaml"
        overlay.write_text("state:\n  mode: persistent\n  directory: " +
                           json.dumps(str(directory / "state")) + "\n", encoding="utf-8")
        manifests = ["-f", str(root / "slimfaas.local.yaml"), "-f", str(overlay)]
        subprocess.run(command + ["validate"] + manifests, cwd=root, check=True, timeout=60)
        for attempt in range(2):
            with running_cluster(command + ["up"] + manifests, root, output / f"startup-{attempt}.log"):
                exercise_cluster(first_start=attempt == 0)
    print("Native local passed: three nodes, dashboard, sync, job, both Stream broadcast modes, persistent restart.")


if __name__ == "__main__":
    main()
