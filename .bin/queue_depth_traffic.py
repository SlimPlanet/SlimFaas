"""Traffic on the depth cluster itself. Keep fan-out, admission and depth journals separate."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import http.client
import json
import mmap
from pathlib import Path
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
STREAM = "/data/streams/depth"
SUBSCRIBERS = ("depth-ack", "depth-callback", "depth-retry")


def functions(worker, fixture, output, control):
    source = (ROOT / "slimfaas.local.yaml").read_text().split("  fibonacci2:", 1)[1]
    policy = json.JSONDecoder().raw_decode(source.split("SlimFaas/Admission: |", 1)[1].lstrip())[0]
    policy["Shared"]["Rules"] = [r for r in policy["Shared"]["Rules"] if "Query" in r]
    policy["Sync"].update(Mode="Local", MaxPendingPerGateway=512)
    policy["Async"] = {"UseMetrics": True}
    annotations = {"SlimFaas/Function": "true", "SlimFaas/MinIdleReplicas": "3",
                   "SlimFaas/MinActiveReplicas": "3", "SlimFaas/NumberParallelRequest": "30",
                   "SlimFaas/NumberParallelRequestPerPod": "10", "prometheus.io/path": "/metrics",
                   "prometheus.io/port": "{port}", "prometheus.io/scrape": "true",
                   "SlimFaas/Admission": json.dumps(policy)}
    items = {"fibonacci2": {"command": ["dotnet", str(worker)], "workingDirectory": str(worker.parent),
             "environment": {"SlimFaas__BaseUrl": "http://127.0.0.1:30120", "AdmissionTour": "true",
                             "SlimFaas__FunctionName": "fibonacci2", "Logging__LogLevel__Default": "Warning",
                             "Fibonacci__ReceiptDirectory": str(output / "admission-receipts")},
             "annotations": annotations}}
    if control:
        return items
    for name in SUBSCRIBERS:
        items[name] = {
            "command": [sys.executable, str(fixture), "--journal-directory", str(output / name)],
            "workingDirectory": str(ROOT), "environment": {"CHAOS_FUNCTION": name, "CHAOS_STREAM_PROBE": "1"},
            "annotations": {"SlimFaas/Function": "true", "SlimFaas/MinIdleReplicas": "1",
                "SlimFaas/NumberParallelRequest": "1", "SlimFaas/NumberParallelRequestPerPod": "1",
                "SlimFaas/SubscribeStream": "Public:depth", "SlimFaas/StreamMaxLength": "3",
                "SlimFaas/StreamMaxAge": "24h", "SlimFaas/Configuration": json.dumps({"DefaultAsync": {
                    "HttpTimeout": 240, "TimeoutRetries": [60], "HttpStatusRetries": [500, 504]}})}}
    return items


def probe(port, kind, behavior, started=None):
    chat = kind == "chat"
    start = time.monotonic()
    elapsed = lambda: (time.monotonic() - start) * 1000
    row = dict(port=port, kind=kind, behavior=behavior, status=0, events=[], outcome="cut")
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=40)
    try:
        delay = 30000 if behavior == "restart" else 3000 if behavior in ("cancel", "long") else 250
        path = "v1/chat/completions" if chat else "tour/events"
        connection.request("POST" if chat else "GET",
                           f"/function/fibonacci2/{path}?delay={delay}&kvBlocks=1",
                           b'{"model":"demo","stream":true,"messages":[]}' if chat else None,
                           {"Content-Type": "application/json"})
        response = connection.getresponse()
        row["status"] = response.status
        if response.status != 200 or response.headers.get_content_type() != "text/event-stream":
            raise ValueError("unexpected status or content type")
        first = response.read(1)
        row["first_ms"] = elapsed()
        event = []
        values = []
        while True:
            line = first + response.readline(4096)
            first = b""
            if not line:
                break
            if line.strip():
                event.append(line.strip())
                continue
            if not event:
                continue
            row["events"].append(elapsed())
            if chat and event != [b"data: [DONE]"]:
                payload = json.loads(event[0].removeprefix(b"data: "))
                choice = payload["choices"][0]
                if (len(event) != 1 or payload["object"] != "chat.completion.chunk" or choice["index"] != 0
                        or choice.get("finish_reason") != ("stop" if values else None)):
                    raise ValueError("bad chat delta")
                values.append(choice["delta"]["content"])
            else:
                values.append(b"\n".join(event).decode())
            event.clear()
            if started is not None:
                started.set()
            if behavior == "cancel":
                response.close()
                row["outcome"] = "cancelled"
                break
            if behavior == "slow":
                time.sleep(.15)
        expected = ["Hello", " from SlimFaas", "data: [DONE]"] if chat else ["event: ready\ndata: hello", "data: done"]
        if behavior == "cancel":
            if values != expected[:1]:
                raise ValueError("cancelled before first event")
        elif behavior == "restart" and values == expected[:1]:
            row["outcome"] = "restart"
        elif event or values != expected or row["events"][-1] - row["events"][0] < delay * .5:
            raise ValueError(f"bad order, truncated or buffered: {values}")
        else:
            row["outcome"] = "complete"
    except (OSError, http.client.HTTPException, ValueError, IndexError, KeyError) as error:
        row["error"] = repr(error)
        row["outcome"] = "restart" if behavior == "restart" and row["events"] else "cut"
    finally:
        connection.close()
        row["ms"] = elapsed()
    return row


class Traffic:
    def __init__(self, args, output, ports, chaos):
        self.args, self.output, self.ports = args, output, ports
        self.request, self.wait = chaos["request"], chaos["wait_until"]
        self.publications = {}
        self.index = 0

    def record(self, name, data):
        with (self.output / (name + ".jsonl")).open("a") as stream:
            print(json.dumps(dict(time=time.time(), **data)), file=stream)

    def ready(self):
        for port in self.ports:
            self.wait("three Fibonacci workers", lambda: self.replicas(port), 80)
            if self.request(port, "/function/fibonacci2/hello/admission", timeout=20)[2] != b"Hello admission!":
                raise ValueError("HTTP content mismatch")
        if not self.args.metrics_control:
            self.wait("three Stream subscriptions", lambda: all(
                self.request(port, f"{STREAM}/functions/{name}")[0] == 200
                for port in self.ports for name in SUBSCRIBERS), 60)

    def replicas(self, port):
        status, _, body = self.request(port, "/status-function/fibonacci2")
        return status == 200 and json.loads(body)["NumberReady"] == 3

    def load(self, phase, count):
        control = self.args.metrics_control
        target = self.output / phase
        target.mkdir()
        driver = self.args.driver.resolve()
        command = (["dotnet"] if driver.suffix == ".dll" else []) + [
            str(driver), "admission", "--scenario", "mixed" if control else "streaming",
            "--mode", "Local", "--node-urls", ",".join(f"http://127.0.0.1:{p}" for p in self.ports),
            "--concurrency", "32" if control else "16", "--distribution", "balanced",
            "--stream-delay-ms", "50", "--warmup-messages", "400" if control else "0",
            "--messages", str(count), "--output", str(target)]
        if control:
            command += ["--receipts", str(self.output / "admission-receipts")]
        self.record("traffic", dict(phase=phase, command=command))
        with (target / "driver.log").open("x") as log:
            subprocess.run(command, check=True, stdout=log, stderr=subprocess.STDOUT, timeout=350)
        row = json.loads((target / "admission.json").read_text())
        if row["Failures"] or (control and row["Integrity"] is not True):
            raise ValueError(f"{phase} admission errors")

    def probes(self, phase):
        with ThreadPoolExecutor(6) as pool:
            jobs = [pool.submit(probe, port, kind, behavior)
                    for port, behavior in zip(self.ports, ("long", "slow", "cancel")) for kind in ("events", "chat")]
            rows = [job.result() for job in jobs]
        self.record("probes", dict(phase=phase, probes=rows))
        if any(row["outcome"] not in ("complete", "cancelled") for row in rows):
            raise ValueError(f"{phase} streaming probe failed")
        # Query the three actual allocations, independent of gateway selection.
        allocations = json.loads((self.output / "state/.slimfaas-local.json").read_text())["portAllocations"]
        ports = [allocations[f"function:fibonacci2:{i}"] for i in range(3)]

        def released():
            metrics = []
            for port in ports:
                status, _, raw = self.request(port, "/metrics")
                counters = {line.split()[0]: float(line.split()[1]) for line in raw.decode().splitlines()
                            if line.startswith(("worker_queue_depth ", "demo_kv_cache_blocks "))}
                if status != 200 or counters != {"worker_queue_depth": 0, "demo_kv_cache_blocks": 0}:
                    return False
                metrics.append(counters)
            self.record("slots", dict(phase=phase, ports=ports, workers=metrics))
            return True

        self.wait("all workers released streaming slots", released, 15)
        self.ready()

    def publish(self, phase):
        port = self.ports[self.index % 3]
        self.index += 1
        body = (phase.encode() + bytes(range(256))) * 4
        digest = hashlib.sha256(body).hexdigest()
        self.record("streams", dict(phase=phase, intent=digest, port=port))
        status, _, raw = self.request(port, "/publish-stream/depth/consume", "POST", body,
            {"X-Chaos-Id": phase, "X-Chaos-Sha256": digest, "Content-Type": "application/octet-stream"})
        if status != 202:
            raise ValueError(f"Stream publish {phase}: {status}")
        message = json.loads(raw)["MessageId"]
        self.record("streams", dict(phase=phase, accepted=message))
        self.publications[phase] = (message, body)
        return message

    def receipts(self, name, phase):
        records = []
        for path in (self.output / name).glob("receipts-*.jsonl"):
            for line in path.read_text().splitlines():
                row = json.loads(line)
                if row["event"] == "completed" and row["id"] == phase:
                    records.append(row)
        return sorted(records, key=lambda row: row["utc"])

    def states(self):
        return [json.loads(self.request(self.ports[0], f"{STREAM}/functions/{name}")[2]) for name in SUBSCRIBERS]

    def check(self, phase, held=False):
        message, body = self.publications[phase]
        def settled():
            states = self.states()
            if held:
                return (states[0]["Lag"] == 0 and states[1]["WaitingForCallbackCount"] == 1
                        and states[2]["RetryScheduledCount"] == 1)
            return all(not any(s[k] for k in ("Lag", "PendingCount", "WaitingForCallbackCount",
                       "RetryScheduledCount", "FailedCount", "RetentionGapCount")) for s in states)
        self.wait("subscriber states for " + phase, settled, 100)
        for port in self.ports:
            self.wait("replicated Stream body", lambda:
                self.request(port, f"{STREAM}/messages/{message}/body")[2] == body, 15)
        for name in SUBSCRIBERS:
            receipts = self.receipts(name, phase)
            expected = [200]
            if phase == "full":
                if name == "depth-retry":
                    expected = [500] if held else [500, 200]
                if name == "depth-callback":
                    expected = [202]
            if [r["status"] for r in receipts] != expected or any(
                    r["bytes"] != len(body) or r["sha256"] != hashlib.sha256(body).hexdigest() for r in receipts):
                raise ValueError(f"Stream receipt mismatch {phase}/{name}: {receipts}")
        self.record("streams", dict(phase=phase, held=held, states=self.states()))

    def phase(self, phase):
        self.publish(phase)
        self.check(phase)
        self.probes(phase)
        self.load(phase + "-http", 600 if phase == "idle" else 3000)

    def snapshot(self):
        self.probes("full")
        self.load("full-http", 600)
        self.publish("full")
        self.check("full", True)
        # Require the actual new body and both pending states in each published
        # file. A counter read may lag, and a previous writer can still be active.
        def latest():
            return [max(folder.glob("*-*"), key=lambda p: int(p.name.split("-")[0]), default=None)
                    for folder in (self.output / "state/data" / f"slimfaas-{i}/db" for i in range(3))]

        def indexes(files):
            return [int(p.name.split("-")[0]) if p else 0 for p in files]

        before = indexes(latest())
        keys = [b"WaitingForCallback", b"RetryScheduled", self.publications["full"][1]]
        for i in range(1100):
            code = self.request(self.ports[i % 3], "/data/sets/depth-barrier", "POST", str(i).encode(),
                                {"Content-Type": "application/octet-stream"})[0]
            if not 200 <= code < 300:
                raise ValueError(f"snapshot barrier failed {code}")
            if i % 10:
                continue
            files = latest()
            if any(b <= a for a, b in zip(before, indexes(files))):
                continue
            try:
                positions = []
                for path in files:
                    with path.open("rb") as stream, mmap.mmap(stream.fileno(), 0, access=mmap.ACCESS_READ) as snapshot:
                        positions.append([snapshot.find(key) for key in keys])
            except FileNotFoundError:
                continue
            if all(min(p) >= 0 for p in positions):
                self.record("streams", dict(phase="snapshot", before=before, after=indexes(files),
                                             offsets=positions, writes=i+1))
                break
        else:
            raise ValueError("No complete publication past pending callbacks")
        self.check("full", True)

    def restore(self):
        self.check("full", True)
        message = self.publications["full"][0]
        element = self.receipts("depth-callback", "full")[0]["element_id"]
        path = f"{STREAM}/functions/depth-callback/ack/{message}"
        status = self.request(self.ports[1], path, "POST", b"", {"SlimFaas-Element-Id": element})[0]
        self.record("streams", dict(phase="restored", callback=status))
        if status != 204:
            raise ValueError(f"callback rejected: {status}")
        self.check("full")
        late = self.request(self.ports[2], path, "POST", b"", {"SlimFaas-Element-Id": element})[0]
        self.record("streams", dict(phase="late", callback=late))
        if late not in (204, 404, 409, 410):
            raise ValueError(f"unexpected late ACK: {late}")

    def retention(self):
        history = list(self.publications.values())
        for port in self.ports:
            records = json.loads(self.request(port, STREAM)[2])["Items"]
            if [r["Id"] for r in records] != [m for m, _ in history[-3:]]:
                raise ValueError("history order or retention mismatch")
            if self.request(port, f"{STREAM}/messages/{history[0][0]}/body")[0] != 410:
                raise ValueError("retention did not expire first body")
        self.record("streams", dict(phase="retained", retained=3, expired=1, states=self.states()))

    pool = None
    jobs = None
    restarting = False

    def begin(self, name):
        self.pool = ThreadPoolExecutor(2)
        self.restarting = False
        self.name = name
        self.jobs = [self.pool.submit(self.phase, name)]
        self.next_load = time.monotonic() + 30
        self.ordinal = 0

    def progress(self):
        if not self.jobs[0].done():
            return
        self.jobs[0].result()
        if time.monotonic() >= self.next_load:
            self.ordinal += 1
            self.jobs = [self.pool.submit(self.load, f"{self.name}-http-{self.ordinal}", 3000)]
            self.next_load = time.monotonic() + 30

    def finish(self):
        self.jobs[0].result(timeout=360)
        self.close()

    def begin_restart(self):
        import threading
        self.pool = ThreadPoolExecutor(2)
        self.restarting = True
        events = [threading.Event(), threading.Event()]
        self.jobs = [self.pool.submit(probe, port, kind, "restart", event)
                     for port, kind, event in zip(self.ports, ("events", "chat"), events)]
        if not all(event.wait(10) for event in events):
            raise TimeoutError("no event before restart")

    def close(self):
        if self.pool:
            self.pool.shutdown(wait=True, cancel_futures=True)
            self.pool = None
            if self.restarting:
                self.record("probes", dict(phase="restart", probes=[job.result() for job in self.jobs]))
