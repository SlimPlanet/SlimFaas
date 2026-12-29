"""Join workload resource windows to the three-node metrics and external macOS counters."""

import csv
import datetime
import gzip
import json
import sys
from pathlib import Path
from statistics import mean


def utc(v):
    return datetime.datetime.fromisoformat(v).timestamp()


def host_metrics(host, t0, t1):
    if not host:
        return {}
    left = min(range(len(host)), key=lambda i: abs(host[i]["utc"] - t0))
    right = min(range(left + 1, len(host)), key=lambda i: abs(host[i]["utc"] - t1), default=left)
    if right <= left:
        return {}
    samples = host[left : right + 1]
    a, b = samples[0], samples[-1]
    elapsed = b["utc"] - a["utc"]
    diff = [y - x for x, y in zip(a["ticks"], b["ticks"])]
    out = dict(
        host_s=elapsed,
        host_busy_pct=100 * (1 - diff[2] / sum(diff)),
        max_pressure=max(s["pressure"] for s in samples),
        max_swap_mib=max(s["swap_mib"] for s in samples),
        thermal_alert=any(
            "No thermal warning" not in s["thermal"] or "No performance warning" not in s["thermal"]
            for s in samples
        ),
    )
    for process in ("driver", "target", "node"):
        values = [
            b["procs"][pid][1] - d[1]
            for pid, d in a["procs"].items()
            if d[0] == process and pid in b["procs"]
        ]
        out[process + "_cores"] = (
            sum(values) / elapsed if len(values) == (3 if process == "node" else 1) else None
        )

    def delta(key):
        return b["disk"][key] - a["disk"][key]

    for io in ("Read", "Write"):
        count = delta("Operations (" + io + ")")
        out[io.lower() + "_mib_s"] = delta("Bytes (" + io + ")") / elapsed / 2**20
        out[io.lower() + "_io_us"] = (
            delta("Total Time (" + io + ")") / count / 1000 if count else None
        )
    return out


def counters(directory):
    parsed = []
    for line in gzip.open(directory / "metrics.jsonl.gz", "rt"):
        doc = json.loads(line)
        nodes = []
        for item in doc["nodes"]:
            values = {}
            for raw in item.get("raw", "").splitlines():
                if raw.startswith(("slimdata_", "system_runtime_dotnet_")):
                    k, v, *_ = raw.split()
                    values[
                        k.split("{")[0]
                        .removeprefix("slimdata_")
                        .removeprefix("system_runtime_dotnet_")
                    ] = float(v)
            if "gc_heap_total_allocated" in values and "batch_local_delay_milliseconds" in values:
                nodes.append(values)
        if len(nodes) == 3:
            parsed.append((utc(doc["utc"]), nodes))
    return parsed


def analyze(directory, host):
    result = json.loads((directory / "results.json").read_text())
    samples = counters(directory)
    windows = []
    tiers = []
    for r in result["LatencyRuns"] + result["AsyncWorkloads"]:
        tag = dict(
            block=directory.parent.parent.name.split("-")[-1],
            role=directory.parent.name,
            mode=r.get("Mode", r["LoadShape"]),
            size=r["PayloadBytes"],
            c=r["Concurrency"],
            rep=r["Repetition"],
        )
        res = r.get("AsyncResources") or r["Resources"].get("Evidence") or r["Resources"]
        t0 = utc(res["StartedAtUtc"])
        t1 = utc(res["FinishedAtUtc"])
        n = r.get("Completed", r.get("Accepted"))
        a = min(range(len(samples)), key=lambda i: abs(samples[i][0] - t0))
        b = min(range(a + 1, len(samples)), key=lambda i: abs(samples[i][0] - t1), default=a)
        span = samples[a : b + 1]

        def delta(k):
            return sum(y[k] - x[k] for x, y in zip(span[0][1], span[-1][1]))

        def high(k):
            return max(sum(n[k] for n in group) for _, group in span)

        def allrows(k):
            return [n[k] for _, group in span for n in group]

        leaders = [
            tuple(i for i, node in enumerate(group) if node["raft_has_leader_lease"])
            for _, group in span
        ]
        known = [x[0] for x in leaders if len(x) == 1]
        leader = [group[i] for (_, group), ids in zip(span, leaders) for i in ids]

        def avg(k):
            return mean(row[k] for row in leader) if leader else None

        delivery = r.get("AsyncDelivery") or r.get("Delivery") or {}
        windows.append(
            dict(
                **tag,
                start_utc=res["StartedAtUtc"],
                end_utc=res["FinishedAtUtc"],
                monitor_s=span[-1][0] - span[0][0],
                allocation_b_op=delta("gc_heap_total_allocated") / n,
                gc_pause_ms=delta("gc_pause_time") * 1000,
                monitor_contentions=delta("monitor_lock_contentions"),
                pool_threads_max=high("thread_pool_thread_count"),
                pool_backlog_max=high("thread_pool_queue_length"),
                wal_max_mib=high("wal_bytes_since_snapshot") / 2**20,
                snapshot_duration_max_ms=max(allrows("snapshot_last_duration_milliseconds")),
                snapshot_activity=max(allrows("snapshot_in_progress")),
                snapshot_size_max=max(allrows("snapshot_last_size_bytes")),
                leader_samples=len(known),
                leader_changes=sum(x != y for x, y in zip(known, known[1:])),
                no_lease_samples=len(span) - len(known),
                raft_sample_ms=avg("command_batch_last_raft_latency_milliseconds"),
                producer_wait_sample_ms=avg("command_batch_last_max_queue_wait_milliseconds"),
                batch_size_sample=avg("command_batch_last_operations"),
                queue_wait_sample_ms=mean(
                    allrows("batch_last_latency_sensitive_wait_milliseconds")
                ),
                arrival_p50_ms=delivery.get("ArrivalP50Milliseconds"),
                **host_metrics(host, t0, t1),
            )
        )
        for i in range(3):
            values = [group[i] for _, group in span]
            delay = [n["batch_local_delay_milliseconds"] for n in values]
            rates = [n["batch_local_requests_per_second"] for n in values]
            tiers.append(
                dict(
                    **tag,
                    node=i,
                    samples=len(values),
                    leader_samples=known.count(i),
                    mutations_s=mean(rates),
                    min_s=min(rates),
                    max_s=max(rates),
                    low_pct=100 * mean(n["batch_low_load_fast_path_active"] for n in values),
                    medium_pct=100 * delay.count(225) / len(delay),
                    high_pct=100 * delay.count(100) / len(delay),
                    tier_changes=sum(x != y for x, y in zip(delay, delay[1:])),
                    forced_flushes=values[-1].get("batch_forced_flush_total", 0)
                    - values[0].get("batch_forced_flush_total", 0),
                )
            )
    return windows, tiers


def export(root):
    host = root.parent / (root.name + "-host.jsonl")
    samples = (
        [r for s in host.read_text().splitlines() if "error" not in (r := json.loads(s))]
        if host.exists()
        else []
    )
    sets = [
        analyze(file.parent, samples)
        for file in sorted(root.glob("http-attempt-*/*/workload/results.json"))
    ]
    out = root.parent / (root.name + "-review")
    out.mkdir(exist_ok=True)
    for name, groups in zip(("windows", "tiers"), zip(*sets)):
        rows = [r for group in groups for r in group]
        with (out / (name + ".csv")).open("w") as stream:
            writer = csv.DictWriter(
                stream, fieldnames=list(max(rows, key=len)), lineterminator="\n"
            )
            writer.writeheader()
            for row in rows:
                writer.writerow(
                    {k: round(v, 5) if isinstance(v, float) else v for k, v in row.items()}
                )
        print(name, len(rows))


if __name__ == "__main__":
    for directory in sys.argv[1:]:
        export(Path(directory))
