#!/usr/bin/env python3
"""Render the two inputs to the three-node kind experiment without contacting a cluster."""
import argparse
import copy
import json
from pathlib import Path
import re
import runpy
from types import SimpleNamespace

ROOT = Path(__file__).resolve().parents[4]
CAMPAIGN = runpy.run_path(str(ROOT / ".bin/run-kubernetes-campaign.py"))


def env(**values):
    return [{"name": key, "value": value} for key, value in values.items()]


def resources(ns, variant, count, image, dotnet):
    settings = SimpleNamespace(namespace=ns, image=image, controller_image=image, suite="http",
                               probes="normal", source_commit="1a3aab26", workload_args=[], variant=variant, ordinal=1)
    objects, config = CAMPAIGN["resources"](settings)
    output = "/evidence/runs/" + ns
    state = {"name": "state", "mountPath": "/database"}
    for obj in objects:
        kind, name = obj["kind"], obj["metadata"]["name"]
        if kind == "ConfigMap" or (kind == "Service" and name not in ("slimfaas", "slimfaas-http")):
            continue
        if kind == "Deployment" and name != "benchmark-latency":
            continue
        if kind not in ("Deployment", "StatefulSet", "Job"):
            yield obj
            continue

        pod = obj["spec"]["template"]["spec"]
        pod["volumes"] = [{"name": key, "hostPath": {"path": path, "type": "Directory"}}
                          for key, path in (("evidence", "/evidence"), ("results", output))]
        pod["tolerations"] = [{"key": "node-role.kubernetes.io/control-plane", "effect": "NoSchedule"}]
        container = pod["containers"][0]
        pod["containers"] = [container]
        container["imagePullPolicy"] = "Never"
        container["volumeMounts"] = [{"name": "evidence", "mountPath": "/evidence", "readOnly": True},
                                     {"name": "results", "mountPath": output}]
        if kind == "StatefulSet":
            pod.pop("shareProcessNamespace")
            runtime = "runtime" if variant == "R" else "probe"
            container.update(command=[dotnet, "SlimFaas.dll"], workingDir="/evidence/" + runtime)
            container["volumeMounts"].append(state)
            container["ports"].insert(1, {"containerPort": 5002})
            container["env"] += env(ACTIVITY_PROBE=variant, SlimFaas__H2cPorts__0="5002",
                                    SlimData__SnapshotIntervalEntries="1000000",
                                    SlimData__SnapshotIntervalBytes="1073741824")
            pod["initContainers"][0].update(volumeMounts=[state], args=[
                "mkdir -p /database/backup; chmod 0777 /database /database/backup"])
        elif kind == "Deployment":
            for index in range(count):
                function = copy.deepcopy(obj)
                name = "fibonacci2" if index == 0 else f"idle-{index}"
                function["metadata"]["name"] = name
                function["metadata"]["labels"]["app"] = name
                spec = function["spec"]
                spec["replicas"] = int(index == 0)
                spec["selector"]["matchLabels"]["app"] = name
                spec["template"]["metadata"].update(annotations={
                    "SlimFaas/Function": "true", "SlimFaas/MinIdleReplicas": str(spec["replicas"]),
                    "SlimFaas/NumberParallelRequest": "2", "SlimFaas/NumberParallelRequestPerPod": "2"})
                spec["template"]["metadata"]["labels"]["app"] = name
                worker = spec["template"]["spec"]["containers"][0]
                worker.update(command=[dotnet, "Fibonacci.dll"], args=[], workingDir="/evidence/worker",
                              env=env(ASPNETCORE_URLS="http://+:5000", AdmissionTour="true", SlimFaas__FunctionName=name,
                                      Fibonacci__ReceiptDirectory=output + "/receipts", Logging__LogLevel__Default="Warning"))
                yield function
            continue
        else:
            pod.pop("initContainers")
            container.update(command=[dotnet, "SlimFaas.Benchmarks.dll"], workingDir="/evidence/driver", args=[
                "admission", "--node-urls", ",".join(node["http"] for node in config["nodes"]),
                "--scenario", "mixed", "--mode", "Default", "--build", f"{variant}-{count}", "--repetition", "1",
                "--messages", "240", "--concurrency", "256", "--requests-per-second", "80",
                "--stream-delay-ms", "3000", "--output", output, "--receipts", output + "/receipts"])
        yield obj


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("share", type=Path)
    parser.add_argument("namespace")
    parser.add_argument("variant", choices=list("ABCDR"))
    parser.add_argument("count", type=int, choices=[10, 100])
    parser.add_argument("--image", default="mcr.microsoft.com/dotnet/aspnet:11.0.1")
    parser.add_argument("--dotnet", default="/usr/share/dotnet/dotnet")
    args = parser.parse_args()
    if not re.fullmatch(r"activity-[a-z0-9-]{1,30}[a-z0-9]", args.namespace):
        parser.error("Choose a fresh activity-* namespace")
    objects = list(resources(args.namespace, args.variant, args.count, args.image, args.dotnet))
    job, = [obj for obj in objects if obj["kind"] == "Job"]
    objects.remove(job)
    target = args.share / "runs" / args.namespace
    target.mkdir(parents=True, exist_ok=False)
    (target / "receipts").mkdir()
    for index in range(3):
        (target / "state" / "data" / f"slimfaas-{index}").mkdir(parents=True)
    (target / "cluster.json").write_text(json.dumps({"apiVersion": "v1", "kind": "List", "items": objects}))
    (target / "job.json").write_text(json.dumps(job))


if __name__ == "__main__":
    main()
