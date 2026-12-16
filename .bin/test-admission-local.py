#!/usr/bin/env python3
"""Exercise the admission tour with a dedicated Native AOT cluster and real HTTP clients."""

import argparse
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
CHAOS = runpy.run_path(str(ROOT / ".bin/test-slimdata-local-chaos.py"))
Campaign = CHAOS["Campaign"]
wait_until = CHAOS["wait_until"]
PATH = "/function/fibonacci2"
EVENTS = b"event: ready\ndata: hello\n\ndata: done\n\n"


def curl(port, path, *options):
    return ["curl", "-sS", "--max-time", "35", *options, f"http://127.0.0.1:{port}{path}"]


def read(port, path, *options):
    return subprocess.check_output(curl(port, path, *options))


def depth():
    metrics = read(6100, "/metrics", "--http2-prior-knowledge")
    return int(re.search(rb"^worker_queue_depth (\d+)", metrics, re.MULTILINE)[1])


class AdmissionCluster(Campaign):
    def __init__(self, args, mode):
        self.raft = 3362
        self.generation = 1
        self.output = args.output.resolve() / mode
        self.output.mkdir(parents=True)
        self.log = self.output / "supervisor-0.log"
        self.runtime = args.runtime.resolve(strict=True)
        worker = args.worker.resolve(strict=True)
        # Keep the demo policy and isolate the fault test's ports, storage and worker.
        base = (ROOT / "slimfaas.local.yaml").read_text()
        function = base.split("  fibonacci2:", 1)[1].split("  fibonacci3:", 1)[0]
        policy, _ = json.JSONDecoder().raw_decode(function.split("SlimFaas/Admission: |", 1)[1].lstrip())
        policy["Sync"].update(Mode=mode, MaxPendingPerGateway=1, MaxWaitSeconds=6)
        if mode == "Local":
            policy["Async"]["UseMetrics"] = True
        self.overlay = self.output / "faults.yaml"
        self.overlay.write_text(CHAOS["manifest_yaml"]({
            "cluster": {"entrypointPort": 30120, "nodeHttpPortBase": 30121,
                        "nodeH2cPortBase": 30131, "raftPortBase": self.raft},
            "state": {"directory": str(self.output / "state")},
            "processPorts": {"from": 6100, "to": 6199},
            "functions": {"fibonacci2": {
                "command": ["dotnet", str(worker)], "workingDirectory": str(worker.parent),
                "environment": {"SlimFaas__BaseUrl": "http://127.0.0.1:30120"},
                "annotations": {"SlimFaas/DependsOn": "", "SlimFaas/Admission": json.dumps(policy)}
            }},
            "jobs": {job: {"annotations": {"SlimFaas/Schedules": "[]"}} for job in ("fibonacci", "fibonacci5")}
        }))

    def start(self):
        with self.log.open("wb") as stream:
            self.process = subprocess.Popen([self.runtime, "local", "up", "-f", ROOT / "slimfaas.local.yaml",
                                             "-f", self.overlay],
                                            start_new_session=True, stdout=stream, stderr=subprocess.STDOUT)
        def ready():
            if self.process.poll() is not None:
                raise RuntimeError(f"Local startup failed. See {self.log}")
            return all(CHAOS["request"](port, "/ready", timeout=1)[0] == 200 for port in range(30121, 30124))
        wait_until("three gateways", ready, 45)

    def verify_failover(self):
        leader = self.leader()
        assert leader is not None
        pid = self.node_pid(leader)
        if os.getpgid(pid) != self.process.pid or self.process.poll() is not None:
            raise RuntimeError("The gateway is outside this test's process group")
        self.pause(pid, True)
        try:
            wait_until("replacement leader", lambda: self.leader([leader]) is not None, 12)
            assert depth() == 7
        finally:
            self.pause(pid, False)

    def partition(self, mode):
        if (sys.platform != "linux" or os.geteuid() != 0
                or os.readlink("/proc/self/ns/net") == os.readlink("/proc/1/ns/net")):
            raise RuntimeError("Run .bin/run-local-network-chaos.sh --admission inside a disposable Linux VM")
        for port in range(30121, 30124):
            assert read(port, PATH + "/tour/events?delay=1") == EVENTS
        leader = self.leader()
        assert leader is not None
        follower_port = 30121 + (leader + 1) % 3
        rule = ["OUTPUT", "-o", "lo", "-p", "tcp", "--dport", f"{self.raft}:{self.raft + 2}",
                "-m", "comment", "--comment", "slimfaas-admission-test", "-j", "DROP"]
        subprocess.run(["iptables", "-I", *rule], check=True)
        try:
            time.sleep(2)
            assert self.leader() is None
            result = read(follower_port, PATH + "/compute", "-H", "Content-Type: application/json",
                          "-d", '{"input":10,"id":"during-partition"}', "-w", "%{http_code}")
            assert result.endswith(b"503"), result
            assert depth() == 0
        finally:
            subprocess.run(["iptables", "-D", *rule], check=True)
        wait_until("leader after partition", lambda: self.leader() is not None, 30)
        assert read(follower_port, PATH + "/tour/events?delay=1") == EVENTS
        # A positive control proves that the worker's own execution log is visible.
        after = read(follower_port, PATH + "/compute", "-H", "Content-Type: application/json",
                     "-d", '{"input":10,"id":"after-partition"}', "-w", "%{http_code}")
        assert after.endswith(b"200"), after
        wait_until("worker receipt", lambda: b"after-partition" in self.log.read_bytes(), 5)
        executions = [line for line in self.log.read_bytes().splitlines() if b"[fib] body:" in line]
        assert len(executions) == 1 and b"after-partition" in executions[0], executions
        print(mode, "partition 503, recovered SSE and one HTTP 200", flush=True)

    def exercise(self, mode):
        # The POST wakes the worker. Verify the stream through the h2c listener.
        chat = read(30131, PATH + "/v1/chat/completions?delay=1", "--http2-prior-knowledge",
                    "-H", "Content-Type: application/json", "-d", '{"stream":true}')
        assert chat.startswith(b'data: {"id":"chatcmpl-demo"') and chat.endswith(b"\n\ndata: [DONE]\n\n"), chat
        for status in (401, 429):
            body = read(30122, PATH + f"/tour/events?status={status}", "-i")
            assert f"HTTP/1.1 {status}".encode() in body and b"retry-after: 3" in body.lower(), body
        # Bring every follower up to date before applying a one-waiter limit.
        for port in range(30121, 30124):
            assert read(port, PATH + "/tour/events?delay=1") == EVENTS
        if mode == "Local":
            accepted = read(30121, "/async-function/fibonacci2/compute", "-H", "Content-Type: application/json",
                            "-d", '{"input":10}', "-w", "%{http_code}")
            assert accepted.endswith(b"202"), accepted
            wait_until("metric-filtered delivery", lambda: self.log.read_bytes().count(b"[fib] body:") == 1, 10)
            assert json.loads(read(30123, "/data/dead-letters/fibonacci2/quarantine"))["Items"] == []
        streams = []
        try:
            for index in range(9):
                if index == 6:
                    wait_until("six occupied slots", lambda: depth() == 6, 5)
                streams.append(subprocess.Popen(curl(30121 + index % 3, PATH + "/tour/events?delay=16000",
                    "-N", "-w", "%{http_code}"), stdout=subprocess.PIPE))
            wait_until("at least seven streams", lambda: depth() >= 7, 5)
            time.sleep(.5)
            observed = depth()
            print(mode, "concurrent streams", observed, "overshoot", observed - 7, flush=True)
            if mode == "Local":
                return
            assert observed == 7
            # One gateway won the last slot. Its waiting list is empty, the
            # other two are full. Cancel a waiter twice to check prompt removal.
            for _ in range(2):
                statuses = []
                for port in range(30121, 30124):
                    probe = subprocess.run(curl(port, PATH + "/hello/overflow",
                        "--max-time", ".35", "-w", "%{http_code}"), capture_output=True)
                    statuses.append((probe.returncode, probe.stdout))
                assert sorted(statuses) == [(0, b"429"), (0, b"429"), (28, b"000")], statuses
                time.sleep(.15)
            assert b"Hello Called with name: overflow" not in self.log.read_bytes()
            queued = read(30121, "/async-function/fibonacci2/compute", "-H", "Content-Type: application/json",
                          "-d", '{"input":10}', "-w", "%{http_code}")
            assert queued.endswith(b"202"), queued
            wait_until("queued without a dispatch", lambda: b'slimfaas_function_queue_ready_items{function="fibonacci2"} 1'
                       in read(30121, "/metrics"), 4)
            self.verify_failover()
            assert b"[fib] body:" not in self.log.read_bytes()
            results = [s.communicate(timeout=30)[0] for s in streams]
            assert results.count(EVENTS + b"200") == 7, results
            assert results.count(b"503") == 2, results
            wait_until("exactly one async delivery", lambda: self.log.read_bytes().count(b"[fib] body:") == 1, 10)
            assert json.loads(read(30123, "/data/dead-letters/fibonacci2/quarantine"))["Items"] == []
            assert read(30123, PATH + "/tour/events?delay=10") == EVENTS
            aborted = subprocess.run(curl(30132, PATH + "/tour/events?truncate=true",
                                          "--http2-prior-knowledge", "-N", "-w", "%{http_code}"), capture_output=True)
            assert aborted.stdout == b"event: ready\ndata: hello\n\n200", aborted
            assert aborted.returncode in (18, 92), aborted
        finally:
            for stream in streams:
                if stream.poll() is None:
                    stream.terminate()
                stream.wait(timeout=5)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime", type=Path, required=True, help="published SlimFaas executable")
    parser.add_argument("--worker", type=Path, required=True, help="published Fibonacci.dll")
    parser.add_argument("--output", type=Path, required=True, help="fresh directory for state and logs")
    parser.add_argument("--modes", nargs="+", default=["Local", "Strict", "StrictBatched"],
                        choices=["Local", "Strict", "StrictBatched"])
    parser.add_argument("--partition", action="store_true", help="test Raft packet loss in an isolated Linux netns")
    args = parser.parse_args()
    if args.partition and "Local" in args.modes:
        parser.error("--partition requires --modes Strict and/or StrictBatched")
    for mode in args.modes:
        cluster = AdmissionCluster(args, mode)
        try:
            cluster.start()
            if args.partition:
                cluster.partition(mode)
            else:
                cluster.exercise(mode)
        finally:
            if hasattr(cluster, "process") and cluster.process.poll() is None:
                cluster.process.terminate()
                cluster.process.wait(timeout=45)


if __name__ == "__main__":
    main()
