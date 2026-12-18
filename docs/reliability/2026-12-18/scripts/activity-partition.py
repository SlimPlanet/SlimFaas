#!/usr/bin/env python3
"""Exercise the activity manifests on a disposable, three-node Podman kind cluster."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
import subprocess
import time


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def wait(description, predicate):
    until = time.monotonic() + 60
    while time.monotonic() < until:
        if predicate():
            print(description, time.time(), flush=True)
            return
        time.sleep(0.5)
    raise TimeoutError(description)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("config")
    parser.add_argument("cluster")
    parser.add_argument("namespace")
    parser.add_argument("fault", choices=("partition", "slow", "election"))
    args = parser.parse_args()
    ns = args.namespace
    require(args.cluster.startswith("activity611-") and ns.startswith("activity-"), "Wrong test scope")

    def kube(*command):
        return subprocess.check_output(["kubectl", "--kubeconfig", args.config, "--context", "kind-" + args.cluster,
                                        "--namespace", ns, *command], text=True, timeout=60)

    def get(kind, name):
        return json.loads(kube("get", kind, name, "-o", "json"))

    def request(index, path):
        return kube("get", "--raw", f"/api/v1/namespaces/{ns}/pods/slimfaas-{index}:5000/proxy/" + path)

    def metrics(index):
        return {key: float(value) for line in request(index, "metrics").splitlines()
                if line.startswith(("slimdata_raft_", "slimfaas_activity_")) and "{" not in line
                for key, value in [line.split()]}

    def converged():
        return all(m["slimdata_raft_has_consensus"] and m["slimdata_raft_member_count"] == 3 and
                   m["slimdata_raft_local_apply_lag"] == 0 for m in map(metrics, range(3)))

    def replicas():
        return get("deployment", "idle-1")["spec"]["replicas"]

    require(get("namespace", ns)["metadata"]["labels"]["slimfaas-campaign"] == ns, "Unknown campaign")
    template = get("deployment", "idle-1")["spec"]["template"]
    require(template["metadata"]["annotations"]["SlimFaas/TimeoutSecondBeforeSetReplicasMin"] == "5", "Wrong idle timeout")
    wait("consensus", converged)
    wait("initial zero", lambda: replicas() == 0)
    leader, = [i for i in range(3) if metrics(i)["slimdata_raft_has_leader_lease"]]
    follower = (leader + 1) % 3
    target = leader if args.fault == "election" else follower
    pod_name = f"slimfaas-{target}"
    pod = get("pod", pod_name)
    uid = pod["metadata"]["uid"]
    node = pod["spec"]["nodeName"]
    require(node.startswith(args.cluster + "-") and pod["metadata"]["labels"]["slimfaas-campaign"] == ns, "Wrong pod")
    cid = pod["status"]["containerStatuses"][0]["containerID"].split("://")[1]

    def inside(*command):
        return subprocess.check_output(["podman", "exec", node, *command], text=True, timeout=10)

    def verified_pid():
        info = json.loads(inside("crictl", "inspect", cid))
        require(get("pod", pod_name)["metadata"]["uid"] == uid and
                info["status"]["labels"]["io.kubernetes.pod.uid"] == uid and
                "SlimFaas.dll" in info["info"]["runtimeSpec"]["process"]["args"], "Gateway replaced")
        pid = str(info["info"]["pid"])
        require(inside("readlink", f"/proc/{pid}/ns/net") != inside("readlink", "/proc/1/ns/net"), "Shared network")
        return pid

    def rule(action, chain):
        inside("nsenter", "-t", verified_pid(), "-n", "iptables", action, chain, "-p", "tcp", "--dport", "3262",
               "-m", "comment", "--comment", "activity611-" + uid, "-j", "DROP")

    require("Hello" in request(follower, "function/idle-1/hello/activity"), "Wake failed")
    worker = kube("get", "pod", "-l", "app=idle-1", "-o", "jsonpath={.items[0].metadata.name}")
    print("leader", leader, "follower", follower, "fault", args.fault, "target", uid)
    samples = []
    with ThreadPoolExecutor(1) as pool:
        stream = pool.submit(request, follower, "function/idle-1/tour/events?delay=12000")
        wait("worker active", lambda: "worker_queue_depth 1" in kube(
            "get", "--raw", f"/api/v1/namespaces/{ns}/pods/{worker}:5000/proxy/metrics"))
        start = time.monotonic()
        with ExitStack() as cleanup:
            # Drop only outbound requests for the slow case. The follower
            # continues receiving heartbeats while its read is blocked.
            for chain in (["OUTPUT"] if args.fault == "slow" else ["OUTPUT", "INPUT"]):
                rule("-I", chain)
                cleanup.callback(rule, "-D", chain)
            while not stream.done():
                elapsed = time.monotonic() - start
                if args.fault == "slow" and elapsed >= 8:
                    cleanup.close()
                m = metrics(follower)
                replacement = args.fault == "election" and any(
                    metrics(i)["slimdata_raft_has_leader_lease"] for i in range(3) if i != leader)
                samples.append((elapsed, replicas(), m.get("slimfaas_activity_read_barrier_count", 0), replacement))
                print("elapsed, desired, barriers, new leader", samples[-1], flush=True)
                time.sleep(0.35)
        end = time.monotonic()
        result = stream.result()
        require("data: done" in result and end - start >= 10, "Truncated SSE")
    require(samples and all(n > 0 for _, n, _, _ in samples), "Premature reduction")
    if args.fault == "election":
        require(any(new for _, _, _, new in samples), "No election")
    else:
        plateau = [n for t, _, n, _ in samples if 1 < t < 8]
        require(len(plateau) >= 5 and min(plateau) == max(plateau), "No sustained stall")
        wait("barriers resumed", lambda: metrics(follower)["slimfaas_activity_read_barrier_count"] > plateau[-1])
    wait("rejoined", converged)
    wait("final zero", lambda: replicas() == 0)
    print("seconds to zero after stream", time.monotonic() - end)


if __name__ == "__main__":
    main()
