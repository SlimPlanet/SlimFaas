"""Inspect the paced working set using the unchanged benchmark boundaries."""
import csv
import gzip
import json
from pathlib import Path
from statistics import median
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "account"))
from audit import require, seconds


def snapshot(text):
    values = {}
    totals = ("system_runtime_dotnet_gc_last_collection_memory_committed_size", "dotnet_total_memory_bytes",
              "slimdata_command_batch_raft_total", "slimdata_command_batch_producer_total",
              "slimdata_command_batch_operations_total", "slimdata_wal_bytes_since_snapshot",
              "slimdata_batch_forced_flush_total", "slimdata_raft_has_leader_lease")
    for line in text.splitlines():
        if line.startswith("#") or not line:
            continue
        name, number, *_ = line.split()
        key = name.split("{")[0]
        if key in totals:
            require(key not in values, "Repeated metric")
            values[key] = float(number)
        elif 'gc_heap_generation="loh"' in name:
            values[key] = float(number)
        elif key == "slimdata_snapshot_last_trigger" and float(number):
            require("trigger" not in values, "Ambiguous trigger")
            values["trigger"] = name.split('cause="')[1].split('"')[0]
    return values


def at(samples, instant):
    timestamp, group = min(samples, key=lambda row: abs(row[0] - instant))
    require(len(group) == 3 and abs(timestamp - instant) < 1.5, "Missing node or stale sample")
    return timestamp, group


def boundary(samples, entries, instant):
    # The exporter can repeat a snapshot for several scrapes. Match the exact
    # benchmark counter before choosing the closest scrape.
    matches = [(ts, group) for ts, group in samples if abs(ts - instant) < 6 and
               sum(node["slimdata_command_batch_raft_total"] for node in group) == entries]
    require(matches, "Missing matching Raft counter")
    return min(matches, key=lambda row: abs(row[0] - instant))


def observe(folder):
    result = json.loads((folder / "results.json").read_text())
    paced, = [r for r in result["AsyncWorkloads"] if r["LoadShape"] == "paced"]
    steady, = [r for r in result["LatencyRuns"] if r["Mode"] == "async"]
    steady = steady["AsyncResources"]
    samples = paced["Resources"]["Samples"]
    metrics = []
    with gzip.open(folder / "metrics.jsonl.gz", "rt") as stream:
        for line in stream:
            doc = json.loads(line)
            nodes = doc["nodes"]
            if len(nodes) == 3 and all("system_runtime_dotnet_gc_heap_total_allocated" in n.get("raw", "")
                                       for n in nodes):
                require([node["node"] for node in nodes] == [0, 1, 2], "Invalid node identity")
                metrics.append((seconds(doc["utc"]), [snapshot(n["raw"]) for n in nodes]))

    def stamp(sample):
        return median(seconds(n["CapturedAtUtc"]) for n in sample["Nodes"])

    def aggregate(group, name):
        return sum(n[name] for n in group)

    def usage(group, name):
        return round(aggregate(group, name) / 2**20, 3)

    start, finish = seconds(steady["StartedAtUtc"]), seconds(steady["FinishedAtUtc"])
    a, first = boundary(metrics, steady["InitialSnapshot"]["RaftEntries"], start)
    b, last = boundary(metrics, steady["FinalDiagnosticsSnapshot"]["RaftEntries"], finish)
    require(b > a and aggregate(first, "slimdata_raft_has_leader_lease") == 1, "Invalid steady interval")
    leader, = [i for i in range(3) if first[i]["slimdata_raft_has_leader_lease"]]
    require(last[leader]["slimdata_raft_has_leader_lease"] == 1, "Leader moved")

    def change(key):
        require(all(hi[key] >= lo[key] for lo, hi in zip(first, last)), "Counter reset")
        return int(aggregate(last, key) - aggregate(first, key))

    entries = change("slimdata_command_batch_raft_total")
    requests = change("slimdata_command_batch_producer_total")
    operations = change("slimdata_command_batch_operations_total")
    require(operations >= requests >= entries > 0 and entries == steady["RaftEntries"], "Invalid batch totals")
    prefix = "system_runtime_dotnet_gc_last_collection_"
    origin = stamp(samples[0])
    peak = max(samples, key=lambda s: s["WorkingSetBytes"])
    require(peak["WorkingSetBytes"] == paced["Resources"]["PeakWorkingSetBytes"], "Peak mismatch")
    early = min(samples, key=lambda s: abs(stamp(s) - origin - 6))
    require(abs(stamp(early) - origin - 6) < 0.6, "Missing six-second sample")
    for label, sample in (("start", samples[0]), ("six", early), ("end", samples[-1])):
        instant = stamp(sample)
        ts, group = at(metrics, instant)
        require(all(n["trigger"] in ("entries", "bytes") for n in group), "Unexpected snapshot cause")
        yield dict(campaign=folder.parents[2].name, block=folder.parent.parent.name.rsplit("-", 1)[-1],
                   role=folder.parent.name, start_skew_s=round(a - start, 3), end_skew_s=round(b - finish, 3),
                   steady_batches=entries, steady_requests=requests, operations=operations,
                   requests_per_entry=round(requests / entries, 4), forced_flushes=change("slimdata_batch_forced_flush_total"),
                   phase=label, elapsed_s=round(instant - origin, 3), metric_skew_s=round(ts - instant, 3),
                   peak_at_s=round(stamp(peak) - origin, 3), peak_mib=round(peak["WorkingSetBytes"] / 2**20, 3),
                   rss_mib=round(sample["WorkingSetBytes"] / 2**20, 3),
                   wal_since_snapshot_mib=usage(group, "slimdata_wal_bytes_since_snapshot"),
                   nodes_last_trigger_entries=sum(n["trigger"] == "entries" for n in group),
                   gc_committed_mib=usage(group, prefix + "memory_committed_size"),
                   managed_mib=usage(group, "dotnet_total_memory_bytes"),
                   loh_mib=usage(group, prefix + "heap_size"),
                   loh_fragmented_mib=usage(group, prefix + "heap_fragmentation_size"))


if __name__ == "__main__":
    rows = []
    for arg in sys.argv[1:]:
        data = [row for folder in sorted(Path(arg).glob("http-attempt-*/[1-4]-*/workload"))
                for row in observe(folder)]
        require(len(data) in (12, 24), "Incomplete ABBA")
        rows.extend(data)
    writer = csv.DictWriter(sys.stdout, fieldnames=list(rows[0]), lineterminator="\n")
    writer.writeheader()
    writer.writerows(rows)
