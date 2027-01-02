"""Independent RSS, mapping and managed heap windows for dedicated phase diagnostics."""
from collections import defaultdict
from datetime import datetime
import gzip
import json
from pathlib import Path
import statistics
import sys
from review import metrics, save
from traffic import intervals, read_probe, distribution

MIB = 2 ** 20


def near(rows, t):
    return min(rows, key=lambda x: abs(x[0] - t))


def managed(folder):
    samples = list(metrics(folder))
    loh = {}
    with gzip.open(folder / "metrics.jsonl.gz", "rt") as source:
        for line in source:
            sample = json.loads(line)
            t = datetime.fromisoformat(sample["utc"]).timestamp()
            loh[t] = sum(float(row.split()[1]) for node in sample["nodes"]
                         for row in node.get("raw", "").splitlines()
                         if row.startswith('system_runtime_dotnet_gc_last_collection_heap_size{gc_heap_generation="loh"'))
    for t, nodes in samples:
        def total(key):
            return sum(n[key] for n in nodes) / MIB
        yield t, dict(committed=total("gc_last_collection_memory_committed_size"),
                      heap=total("gc_last_collection_heap_size"), loh=loh[t] / MIB,
                      fragmentation=total("gc_last_collection_heap_fragmentation_size"),
                      since_snapshot=total("wal_bytes_since_snapshot"))


def observation(root):
    rss, maps = [], []
    for line in (root / "resident.jsonl").read_text().splitlines():
        sample = json.loads(line)
        if "nodes" not in sample and "maps" not in sample:
            continue
        nodes = list((sample.get("nodes") or sample["maps"]).values())
        t = sample["start"]
        if len(nodes) != 3:
            continue
        def total(key):
            return sum(n[key] for n in nodes) / MIB
        if "nodes" in sample:
            data = dict(rss=total("VmRSS"))
            if "group" in sample:
                data.update(anon=total("RssAnon"), shmem=total("RssShmem"), file=total("RssFile"))
                data.update({"cg_" + field: sample["group"][field] / MIB for field in
                             ("current", "file", "file_mapped", "file_dirty", "anon", "kernel", "sock")})
            rss.append((t, data))
        if "map_wal" in nodes[0]:
            data = dict(wal=total("map_wal"), regions=sum(n["wal_regions"] for n in nodes),
                        cost_ms=(sample["end"] - t) * 1000)
            if "wal_dirty" in nodes[0]:
                data.update(wal_dirty=total("wal_dirty"), mapped_anon=total("map_anon"),
                            mapped_other=total("other_files"), stacks=total("stack"))
            maps.append((t, data))
    return rss, maps


def timelines(root):
    rss, maps = observation(root)
    managed_samples = list(managed(root / "workload"))
    phases = list(intervals(root))
    events, cycles = defaultdict(list), defaultdict(dict)
    for file in sorted((root / "probes").glob("node-*.csv")):
        for t, kind, duration, index, size, fields in read_probe(file)[0]:
            if kind in ("trigger", "snapshot", "sync", "publish", "retireSnapshot"):
                events[kind].append((t, duration))
                cycles[file.stem, index][kind] = (t, duration, size)
    for number, name, start, end, accepted, delivered, _ in phases:
        phase = [(t, r) for t, r in rss if start <= t < end]
        if not phase:
            raise ValueError(f"No resident samples for {root} {name}")
        tag = dict(run=root.name, part=number, step=name)
        peak = max(phase, key=lambda x: x[1]["rss"])
        for label, (t, values) in [("start", phase[0]), ("peak", peak),
                                   ("6s", near(phase, start + 6)), ("end", phase[-1])]:
            mt, mapping = near(maps, t)
            gt, gc = near(managed_samples, t)
            publish = [stamp for stamp, _ in events["publish"] if stamp < t]
            yield "memory", dict(**tag, point=label, offset_s=t - start, samples=len(phase),
                                 after_publish_s=t - max(publish) if publish else None,
                                 map_offset_s=mt - t, gc_offset_s=gt - t, **values, **mapping, **gc)
        row = dict(**tag)
        for kind in ("trigger", "snapshot", "sync", "publish", "retireSnapshot"):
            values = [duration for t, duration in events[kind] if start <= t < end]
            row[kind] = len(values)
            row.update(distribution(kind + "_ms", values))
        yield "snapshots", row
    deltas = []
    for key, cycle in cycles.items():
        if not all(name in cycle for name in ("trigger", "snapshot", "sync", "publish")):
            continue
        start = cycle["trigger"][0]
        finish = cycle["publish"][0]
        if not (rss[0][0] <= start and finish + 2 < rss[-1][0]):
            continue
        row = dict(total_ms=(finish - start) * 1000, size=cycle["publish"][2] / MIB)
        for t, name in [(start, "trigger"), (finish + .5, "half"), (finish + 2, "two")]:
            row[name + "_rss"] = near(rss, t)[1]["rss"]
            # A 10 s vmmap sample cannot resolve sub-second WAL residency changes.
            if "wal_dirty" in maps[0][1]:
                row[name + "_wal"] = near(maps, t)[1]["wal"]
        for metric in ("rss", "wal"):
            if "trigger_" + metric not in row:
                continue
            for name in ("half", "two"):
                row[name + "_" + metric] -= row["trigger_" + metric]
        deltas.append(row)
    if deltas:
        yield "snapshot-deltas", dict(run=root.name, complete=len(deltas),
                                      **{k: statistics.median(v[k] for v in deltas) for k in deltas[0]})


if __name__ == "__main__":
    reports = defaultdict(list)
    for folder in sys.argv[2:]:
        for label, record in timelines(Path(folder)):
            reports[label].append(record)
    for label, records in reports.items():
        save(Path(sys.argv[1]) / (label + ".csv"), records)
