"""Export unpooled role and diagnostic data. Read raw result files, never edit them."""
import csv
from datetime import datetime
import gzip
import json
from pathlib import Path
import statistics
import sys


def save(path, records):
    with path.open("w") as stream:
        writer = csv.DictWriter(stream, fieldnames=list(dict.fromkeys(k for r in records for k in r)),
                                lineterminator="\n")
        writer.writeheader()
        for row in records:
            writer.writerow({k: round(v, 6) if isinstance(v, float) else v for k, v in row.items()})


def metrics(workload):
    with gzip.open(workload / "metrics.jsonl.gz", "rt") as source:
        for line in source:
            sample = json.loads(line)
            nodes = []
            for node in sample["nodes"]:
                data = {}
                for row in node.get("raw", "").splitlines():
                    if row.startswith(("slimdata_", "system_runtime_dotnet_")):
                        name, number, *_ = row.split()
                        key = name.split("{")[0].removeprefix("slimdata_").removeprefix("system_runtime_dotnet_")
                        data[key] = data.get(key, 0) + float(number)
                nodes.append(data)
            if len(nodes) == 3 and all("gc_heap_total_allocated" in n for n in nodes):
                yield datetime.fromisoformat(sample["utc"]).timestamp(), nodes


def attribution(resource, samples, count):
    if not samples or not count:
        return {}
    a, b = [datetime.fromisoformat(resource[k + "AtUtc"]).timestamp() for k in ("Started", "Finished")]
    left, right = [min(range(len(samples)), key=lambda i: abs(samples[i][0] - t)) for t in (a, b)]
    span = samples[left:right + 1]
    if len(span) < 2:
        return {}

    def series(key):
        return [sum(n[key] for n in nodes) for _, nodes in span]

    def delta(key):
        values = series(key)
        return values[-1] - values[0]

    groups = [nodes for _, nodes in span]
    leaders = [i for nodes in groups for i, n in enumerate(nodes) if n["raft_has_leader_lease"]]
    return dict(observed_s=span[-1][0] - span[0][0], alloc_B_op=delta("gc_heap_total_allocated") / count,
                gc_pause_ms=1000 * delta("gc_pause_time"), lock_contentions=delta("monitor_lock_contentions"),
                pool_backlog=max(series("thread_pool_queue_length")),
                snapshot_last_max_ms=max(n["snapshot_last_duration_milliseconds"] for g in groups for n in g),
                wal_start_MiB=series("wal_bytes_since_snapshot")[0] / 2**20,
                wal_max_MiB=max(series("wal_bytes_since_snapshot")) / 2**20,
                leader=statistics.mode(leaders) if leaders else None,
                lease_changes=sum(x != y for x, y in zip(leaders, leaders[1:])),
                transitions=sum(x["batch_local_delay_milliseconds"] != y["batch_local_delay_milliseconds"]
                                for u, v in zip(groups, groups[1:]) for x, y in zip(u, v)))


def measurement(run, samples):
    count = run.get("Completed", run.get("Accepted"))
    arrival = run.get("AsyncDelivery") or run.get("Delivery") or {}
    res = run.get("AsyncResources") or run["Resources"].get("Evidence") or run["Resources"]
    finish = res["FinalProcessSnapshot"]
    return dict(shape=run.get("Mode", run["LoadShape"]), size=run["PayloadBytes"], c=run["Concurrency"],
                rep=run["Repetition"], ok=count, failed=run["Failed"], received=arrival.get("UniqueCount"),
                missing=run.get("AsyncMissing", run.get("Missing")), duplicates=arrival.get("DuplicateCount"),
                http_s=run["RatePerSecond"], delivered_s=arrival["UniqueCount"] / run["CompletionWindowSeconds"]
                if arrival and run["CompletionWindowSeconds"] else None, drain_s=run["DrainSeconds"],
                **{"http_" + p + "_ms": run[p + "Milliseconds"] for p in ("P50", "P95", "P99")},
                **{"arrival_" + p + "_ms": arrival.get("Arrival" + p + "Milliseconds") for p in ("P50", "P95", "P99")},
                cpu_ms_op=res["CpuMillisecondsPerMessage"], entries_op=res["RaftEntriesPerMessage"],
                peak_MiB=res["PeakWorkingSetBytes"] / 2**20, end_MiB=finish["WorkingSetBytes"] / 2**20,
                connections=sum(n["Http11Connections"] + n["Http2Connections"] for n in finish["Nodes"]),
                **attribution(res, samples, count))


def controls(root):
    import runpy
    compare = runpy.run_path(".bin/run-platform-matrix.py")["compare_http"]
    cfg = json.loads((root / "config.json").read_text())
    out = root.parent / (root.name + "-review")
    out.mkdir(exist_ok=True)
    for block in sorted(root.glob("http-attempt-*")):
        for x, y in [("1-before", "4-before"), ("2-after", "3-after")]:
            dest = out / (block.name + "-control-" + x)
            a, b = [block / p / "workload" for p in (x, y)]
            assert cfg["before"] == cfg["after"]
            assert len({json.loads((p / "parameters.json").read_text())["runtime_sha256"] for p in (a, b)}) == 1
            yield block.name, x, y, compare(cfg, a, b, dest)


def matrix(roots, out):
    rows, checks, scales = [], [], []
    for root in roots:
        cfg = json.loads((root / "config.json").read_text())
        campaign = json.loads((root / "matrix.json").read_text())
        prefix = dict(platform=cfg["environment"], campaign=root.name)
        for block in sorted(root.glob("http-attempt-*")):
            key = dict(**prefix, block=int(block.name.split("-")[-1]))
            for role in sorted(block.glob("[1-4]-*")):
                workload = role / "workload"
                size = cfg.get(role.name.split("-")[1] + "_settings", {}).get("wal-chunk-bytes")
                wal = size // 1024 if size else (16 if cfg["environment"] == "macos" else 4)
                tag = dict(**key, role=role.name, wal_KiB=wal)
                if not (workload / "results.json").exists():
                    rows.append(dict(**tag, shape="incomplete"))
                    continue
                doc = json.loads((workload / "results.json").read_text())
                samples = list(metrics(workload))
                for run in doc["LatencyRuns"] + doc["AsyncWorkloads"]:
                    rows.append(dict(**tag, **measurement(run, samples)))
                scales.append(dict(**tag, **doc["Scaling"]))
            comp = json.loads((block / "comparison.json").read_text())
            for pair, decision in comp["pairs"].items():
                checks.append(dict(**key, pair=pair, verdict=decision["verdict"],
                                   failures=" | ".join(decision.get("Failures") or []), campaign_result=campaign["verdict"]))
        with (root.parent / (root.name + "-review/controls.csv")).open() as stream:
            for c in csv.DictReader(stream):
                checks.append(dict(**prefix, block=int(c["block"].split("-")[-1]), pair=c["start"] + "-" + c["end"],
                                   verdict=c["verdict"], failures=" | ".join(json.loads(c["failures"]) or [])))
    for name, items in [("roles", rows), ("checks", checks), ("scale", scales)]:
        save(out / (name + ".csv"), items)


if __name__ == "__main__":
    matrix([Path(p) for p in sys.argv[2:]], Path(sys.argv[1]))
