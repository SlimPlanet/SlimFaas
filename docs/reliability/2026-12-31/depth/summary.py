"""Summarize recovery, historical roles, bursts and endurance without pooling trials."""
import csv
from collections import Counter
import json
import math
from pathlib import Path
import sys
from collect import guard, load, samples, sha

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "2026-12-30/platform"))
from review import save, matrix, metrics


def node_peaks(tag, workload):
    data = [{} for _ in range(3)]
    for _, nodes in metrics(workload):
        for row, node in zip(data, nodes, strict=True):
            for key in ("process_working_set_bytes", "process_managed_heap_bytes",
                        "state_queue_items", "state_queue_head_age_seconds",
                        "snapshot_last_size_bytes", "snapshot_last_duration_milliseconds",
                        "snapshot_published_bytes_total", "snapshot_reused_bytes_total",
                        "snapshot_serialize_seconds_total", "snapshot_flush_seconds_total",
                        "snapshot_publish_seconds_total", "snapshot_capture_seconds_total"):
                if key in node:
                    row[key] = max(row.get(key, 0), node[key])
    for n, row in enumerate(data):
        if row:
            yield dict(run=tag, node=n, **row)


def recovery(root):
    for folder in sorted([*root.glob("fail*/report.json"), *root.glob("fault*/result/report.json")]):
        run = folder.parent
        name = run.parent.name if run.name == "result" else run.name
        result = load(folder)
        audit = load(run / "accounting.json")
        repeated = {a["id"] for a in audit["repeated_successful_id_functions"]}
        repeated_kinds = {r["kind"] for r in samples(run / "client.jsonl") if r.get("id") in repeated}
        with (run / "supervisor-0.log").open(errors="replace") as stream:
            faults = sum("System.AccessViolationException:" in line for line in stream)
        full = sum(r.get("event") == "disk-full" and r["free_bytes"] == 0 for r in samples(run / "client.jsonl"))
        for r in result["results"]:
            if r["phase"] == "payloads":
                continue
            yield dict(run=name, phase=r["phase"], passed=r["passed"], run_passed=result["passed"],
                       full_recovery_s=r.get("full_recovery_seconds"), new_leader_s=r.get("new_leader_observed_seconds"),
                       confirmed_in_run=result["accepted"], unknown_in_run=result["unknown"],
                       missing_in_run=len(result["missing"]), repeated_jobs_in_run=len(audit["repeated_job_executions"]),
                       duplicate_deliveries_in_run=len(audit["repeated_successful_id_functions"]),
                       disk_full_events_in_run=full, repeated_kinds=" ".join(sorted(repeated_kinds)),
                       initial_supervisor_access_violations=faults, report_sha256=sha(folder))


def stream_nodes(root):
    for path in sorted(root.glob("pairsse*/sse*/Metrics-*/admission.json")):
        result = load(path)
        for i in range(3):
            def metrics_at(boundary):
                source = path.parent / f"{boundary}-{30121+i}.prom"
                return {line.split()[0]: float(line.split()[1]) for line in source.read_text().splitlines()
                        if line.startswith(("slimdata_process_", "slimdata_state_", "slimdata_snapshot_"))
                        and "{" not in line}

            start, end = metrics_at("before"), metrics_at("after")
            rss = [sample["Nodes"][i]["WorkingSetBytes"] for sample in result["Resources"]["Samples"]]
            row = dict(run=path.parent.parent.name, role=path.parent.name, node=i, sampled_peak_B=max(rss, default=None))
            for name in ("process_managed_heap_bytes", "state_queue_items", "state_queue_head_age_seconds",
                         "snapshot_last_size_bytes", "snapshot_last_duration_milliseconds"):
                row["end_" + name] = end.get("slimdata_" + name)
            for name in ("process_allocated_bytes", "snapshot_published_bytes", "snapshot_reused_bytes"):
                key = "slimdata_" + name + "_total"
                if key in start and key in end:
                    row[name] = end[key] - start[key]
            yield row


def streams(root):
    for path in sorted(root.glob("pairsse*/sse*/Metrics-*/admission.json")):
        result = load(path)
        for route in sorted({s["Route"] for s in result["Samples"]}):
            requests = [s for s in result["Samples"] if s["Route"] == route]
            values = dict(run=path.parent.parent.name, role=path.parent.name, route=route, count=len(requests),
                          codes=json.dumps(Counter(s["Status"] for s in requests), sort_keys=True),
                          build=result["Build"], integrity=result["Integrity"], failures=result["Failures"],
                          mixed_http_s=result["RequestsPerSecond"],
                          mixed_cpu_ms_op=result["Resources"]["CpuMillisecondsPerMessage"],
                          mixed_peak_B=result["Resources"]["PeakWorkingSetBytes"],
                          **{k: len(v) for k, v in result["Receipts"].items()})
            for name in ("Latency", "FirstByte"):
                points = sorted(s[name] for s in requests if s[name] is not None)
                if points:
                    for p in (50, 95, 99):
                        values[f"{name}_p{p}_ms"] = points[math.ceil(p * len(points) / 100) - 1]
            yield values


def export(root, out):
    out.mkdir(exist_ok=True, parents=True)
    save(out / "recovery.csv", list(recovery(root)))
    save(out / "streams.csv", list(streams(root)))
    save(out / "stream-nodes.csv", list(stream_nodes(root)))
    save(out / "monitors.csv", [dict(run=str(path.parent.relative_to(root)),
                                     stopped=(path.parent / "INCOMPLETE").exists(), **guard(path))
                                for path in sorted(root.glob("**/watch-*/host.jsonl"))])
    roots = [p.parent for p in sorted(root.glob("*/matrix.json")) if (root / (p.parent.name + "-review/controls.csv")).exists()]
    if roots:
        matrix(roots, out)
    long = []
    for path in sorted(root.glob("endure/*/rates.csv")):
        with path.open() as stream:
            long.extend(csv.DictReader(stream))
    save(out / "steady.csv", long)
    readings = []
    for work in sorted(root.glob("**/workload/metrics.jsonl.gz")):
        readings.extend(node_peaks(str(work.parents[1].relative_to(root)), work.parent))
    save(out / "resources.csv", readings)


if __name__ == "__main__":
    export(Path(sys.argv[1]), Path(sys.argv[2]))
