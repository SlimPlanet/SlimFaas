"""Diagnostic only. Require a disposable Podman kind cluster and unique persistent storage."""
import ipaddress
import json
from pathlib import Path
import runpy
import subprocess
import sys
import time

CLUSTER = "slimfaas-lts398-p30"
CONTEXT = "kind-slimfaas-pr506"
CONTROLLER = ".bin/run-kubernetes-campaign.py"
STAGE = "/evidence/runs/.diag"
SWEEP = STAGE + "/sweep/SlimFaas.Benchmarks"


def invoke(*args, **kwargs):
    return subprocess.run(list(map(str, args)), text=True, check=True, stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT, **kwargs).stdout


def launch(root, name, wal, delay, mode, plan):
    ns = "slimfaas-pr506-p30" + name
    kube = root / "kubeconfig"
    workspace = root / name
    workspace.mkdir()
    (workspace / ".keep").touch()
    (workspace / "plan").write_text(f"{name} kind {wal} {mode} {plan}\n")
    args = ["--kubeconfig", str(kube), "--namespace", ns, "--output", str(workspace / "controller")]

    def kubectl(*command, namespace=True):
        return invoke("kubectl", "--kubeconfig", kube, "--context", CONTEXT,
                      *(["-n", ns] if namespace else []), *command)

    actual = kubectl("config", "view", "--minify", "-o", "jsonpath={.contexts[0].context.cluster}", namespace=False)
    if actual != "kind-" + CLUSTER or wal not in (4, 16, 32, 64) or delay not in (0, 500, 1000, 2000, 5000):
        raise ValueError("Isolated cluster or parameters mismatch")
    expected = dict(json.loads((root / "kube/node-uids.json").read_text()))
    nodes = json.loads(kubectl("get", "nodes", "-o", "json", namespace=False))["items"]
    if {n["metadata"]["name"]: n["metadata"]["uid"] for n in nodes} != expected:
        raise ValueError("Cluster changed")
    for node in expected:
        if invoke("podman", "inspect", "--format", '{{index .Config.Labels "io.x-k8s.kind.cluster"}}',
                  node).strip() != CLUSTER:
            raise ValueError("Foreign worker")
    base = "/var/home/core/slimfaas-pr506/runs/" + ns
    invoke("podman", "machine", "ssh", "test ! -e " + base)
    main = runpy.run_path(CONTROLLER)["main"]
    original = main.__globals__["resources"]
    job = None

    def resources(options):
        nonlocal job
        items, config = original(options)
        for obj in list(items):
            if obj["kind"] not in ("Deployment", "StatefulSet", "Job"):
                continue
            pod = obj["spec"]["template"]["spec"]
            app = pod["containers"][0]
            if obj["kind"] == "StatefulSet" and mode == "meter":
                pod["volumes"].append(dict(name="diagnostic", hostPath=dict(path=STAGE + "/meter", type="Directory")))
                app["volumeMounts"].append(dict(name="diagnostic", mountPath="/app", readOnly=True))
                app["env"].append(dict(name="SLIMFAAS_PROBES", value="/database"))
            if obj["metadata"]["name"] == "benchmark-latency":
                app["command"] = [SWEEP]
            if obj["kind"] == "Job":
                app["command"][app["command"].index("/tools/benchmark/SlimFaas.Benchmarks")] = SWEEP
                app.setdefault("env", []).append(dict(name="SLIMFAAS_SWEEP", value=plan))
                job = obj
                items.remove(obj)
        return items, config

    main.__globals__["resources"] = resources
    sys.argv = [CONTROLLER, "launch", *args, "--suite", "http", "--probes", "normal", "--image",
                (root / "runtime.digest").read_text().strip(), "--controller-image",
                (root / "controller.digest").read_text().strip(), "--variant", "before", "--ordinal", "1",
                "--source-commit", (root / "guard.commit").read_text().strip(),
                "--duration", "12", "--warmup", "0", "--repetitions", "1", "--payload-bytes", "4096",
                "--concurrency", "256"]
    if wal != 4:
        sys.argv += ["--wal-chunk-bytes", str(wal * 1024)]
    if main() or not job:
        raise RuntimeError("Deployment failed")
    jobpath = workspace / "driver.json"
    jobpath.write_text(json.dumps(job, indent=2))
    peers, probes = [], []

    def node_exec(node, *cmd):
        return invoke("podman", "exec", node, *cmd)

    try:
        kubectl("rollout", "status", "statefulset/slimfaas", "--timeout=150s")
        for i in range(3):
            pod = json.loads(kubectl("get", "pod", f"slimfaas-{i}", "-o", "json"))
            node = pod["spec"]["nodeName"]
            ip = str(ipaddress.IPv4Address(pod["status"]["podIP"]))
            status = next(c for c in pod["status"]["containerStatuses"] if c["name"] == "runtime")
            cid = status["containerID"].split("://")[1]
            inspect = json.loads(node_exec(node, "crictl", "inspect", cid))
            pid = int(inspect["info"]["pid"])
            if (node not in expected or not node.startswith(CLUSTER + "-worker") or pid <= 1 or
                    inspect["status"]["labels"]["io.kubernetes.pod.uid"] != pod["metadata"]["uid"]):
                raise ValueError("Unexpected runtime identity")
            address = node_exec(node, "nsenter", "-t", pid, "-n", "ip", "-4", "addr", "show", "eth0")
            if f"inet {ip}/" not in address:
                raise ValueError("Wrong network namespace")
            peers.append((node, ip, pid))
        if len({n for n, _, _ in peers}) != 3:
            raise ValueError("Anti-affinity failed")
        (workspace / "peers.json").write_text(json.dumps(peers))
        if mode == "meter":
            for i, (node, ip, pid) in enumerate(peers):
                def link(*cmd):
                    return node_exec(node, "nsenter", "-t", pid, "-n", *cmd)
                if delay:
                    # Only traffic to the other two runtime pod IPs, never the worker or VM root namespace.
                    link("tc", "qdisc", "add", "dev", "eth0", "root", "handle", "1:", "prio", "bands", "3",
                         "priomap", *(["0"] * 16))
                    link("tc", "qdisc", "add", "dev", "eth0", "parent", "1:3", "handle", "30:",
                         "netem", "delay", f"{delay}us")
                    for _, remote, _ in peers:
                        if ip != remote:
                            link("tc", "filter", "add", "dev", "eth0", "protocol", "ip", "parent", "1:",
                                 "prio", "1", "u32", "match", "ip", "dst", remote + "/32", "flowid", "1:3")
                stem = f"/evidence/runs/{ns}/net{i}"
                node_exec(node, "sh", "-ec", f"test ! -e {stem}.csv")
                invoke("podman", "exec", "-d", node, "sh", "-ec",
                       f"echo $$ > {stem}.pid; exec nsenter -t {pid} -n {STAGE}/flows eth0 >{stem}.csv 2>{stem}.json")
                probes.append((node, stem))
            for i, (node, ip, pid) in enumerate(peers):
                peer = peers[(i + 1) % 3][1]
                output = node_exec(node, "nsenter", "-t", pid, "-n", "-r", "/bin/ping", "-c", "10",
                                   "-i", "0.1", "-W", "2", peer)
                (workspace / f"ping{i}.txt").write_text(output)
                (workspace / f"snmp{i}-before").write_text(node_exec(node, "cat", f"/proc/{pid}/net/snmp"))
        kubectl("apply", "-f", jobpath)
        print("started", ns, peers, flush=True)
        for _ in range(200):
            state = json.loads(kubectl("get", "job", "campaign-driver", "-o", "json")).get("status", {})
            if state.get("succeeded"):
                break
            if state.get("failed"):
                raise RuntimeError("Driver failed")
            time.sleep(5)
        else:
            raise TimeoutError("Driver")
        if mode == "meter":
            for i, (node, _, pid) in enumerate(peers):
                (workspace / f"snmp{i}-after").write_text(node_exec(node, "cat", f"/proc/{pid}/net/snmp"))
                (workspace / f"tc{i}.txt").write_text(node_exec(node, "nsenter", "-t", pid, "-n", "tc", "-s",
                                                               "qdisc", "show", "dev", "eth0"))
    finally:
        try:
            for node, stem in probes:
                node_exec(node, "sh", "-ec", f'p=$(cat {stem}.pid); test "$(readlink /proc/$p/exe)" = '
                          f'"{STAGE}/flows"; kill -TERM "$p"')
            time.sleep(1)
            invoke(sys.executable, CONTROLLER, "collect", *args)
        finally:
            invoke(sys.executable, CONTROLLER, "stop", *args)
        with subprocess.Popen(["podman", "machine", "ssh", "tar", "-C", base, "-czf", "-", "."],
                              stdout=subprocess.PIPE) as stream:
            subprocess.run(["tar", "xzf", "-", "-C", workspace], stdin=stream.stdout, check=True)
            if stream.wait():
                raise RuntimeError("VM export")


if __name__ == "__main__":
    import re
    root, name, size, delay, mode, plan = sys.argv[1:]
    if not re.fullmatch(r"[a-z0-9]{1,14}", name) or mode not in ("guard", "meter"):
        raise ValueError("Invalid run")
    launch(Path(root), name, int(size), int(delay), mode, plan)
