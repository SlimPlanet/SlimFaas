"""Locate large scheduling gaps and queue peaks before drawing conclusions about endurance."""
from collections import Counter
import json
from pathlib import Path
import struct
import sys

from review import metrics, save

EPOCH = 621355968000000000


def event_windows(root):
    folder = root / "workload"
    run = json.loads((folder / "part-01.json").read_text())
    delivery = run["AsyncDelivery"]["Received"]
    rows = list(metrics(folder))
    host = root.parent / (root.name + "-host.jsonl")
    loads = [json.loads(s) for s in host.read_text().splitlines() if '"error"' not in s] if host.exists() else []
    timestamps = []
    late = Counter()
    done = Counter()
    with (folder / "part-01.ticks").open("rb") as f:
        while chunk := f.read(24 * 8192):
            for start, finish, delay in struct.iter_unpack("<qqq", chunk):
                timestamps.append(start)
                bucket = start // 1_000_000
                late[bucket] = max(late[bucket], delay)
                done[finish // 1_000_000] += 1
    timestamps.sort()
    begin = timestamps[0] // 1_000_000
    issued = Counter(x // 1_000_000 for x in timestamps)
    gap = max((b - a, a) for a, b in zip(timestamps, iter(timestamps[1:])))
    end = max(max(map(int, delivery)), max(done))
    pending, peak = 0, {}
    for i in range(begin, end + 1):
        pending += issued[i] - delivery.get(str(i), 0)
        peak[i] = pending
    if pending:
        raise ValueError(f"{pending} unmatched")
    for event, tick, elapsed in [("send_gap", gap[1] // 1_000_000, gap[0] / 1e7),
                                 ("backlog", max(peak, key=peak.get), 0),
                                 ("schedule", max(late, key=late.get), 0)]:
        lo = tick / 10 - EPOCH / 1e7 - 3
        hi = lo + 6 + elapsed
        frames = [(t, nodes) for t, nodes in rows if lo <= t <= hi]
        samples = [v for v in loads if lo <= v["utc"] <= hi]
        record = dict(run=root.name, event=event, offset_s=(tick - begin) / 10, gap_s=elapsed if elapsed else None,
                      outstanding=peak[tick], schedule_lag_ms=late[tick] / 1e6,
                      sent_100ms=issued[tick], responses_100ms=done[tick], arrivals_100ms=delivery.get(str(tick), 0),
                      scrapes=len(frames))
        if frames:
            def totals(key):
                return [sum(n[key] for n in nodes) for t, nodes in frames]
            gc = totals("gc_pause_time")
            record.update(gc_pause_ms=(gc[-1] - gc[0]) * 1000, gc_committed_MiB=max(totals(
                "gc_last_collection_memory_committed_size")) / 2**20, max_queue=max(totals("state_queue_items")) / 3,
                max_snapshot_ms=max(node["snapshot_last_duration_milliseconds"] for _, nodes in frames for node in nodes),
                active_snapshot_samples=sum(v > 0 for v in totals("snapshot_in_progress")),
                missing_leases=sum(v == 0 for v in totals("raft_has_leader_lease")),
                max_scrape_gap_s=max([t2 - t1 for (t1, _), (t2, _) in zip(frames, frames[1:])] or [0]))
        if len(samples) >= 2:
            a, b = samples[0], samples[-1]
            dt = b["utc"] - a["utc"]
            diff = [y - x for x, y in zip(a["ticks"], b["ticks"])]
            if sum(diff):
                record["host_busy_pct"] = 100 * (1 - diff[2] / sum(diff))
            record["swap_MiB"] = max(s["swap_mib"] for s in samples)
            record["pressure"] = max(s["pressure"] for s in samples)
            for role in ("driver", "target", "node"):
                values = [b["procs"][pid][1] - proc[1] for pid, proc in a["procs"].items()
                          if proc[0] == role and pid in b["procs"]]
                if values:
                    record[role + "_cores"] = sum(values) / dt
            record["host_sample_gap_s"] = max(y["utc"] - x["utc"] for x, y in zip(samples, samples[1:]))
        yield record


if __name__ == "__main__":
    save(Path(sys.argv[1]), [record for path in sys.argv[2:] for record in event_windows(Path(path))])
