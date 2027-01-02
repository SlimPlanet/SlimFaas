"""Separate schedule delay, 202 responses, target arrivals and queue drain on the same host clock."""
from collections import Counter
import json
from pathlib import Path
import math
import statistics
import struct
import sys
from review import measurement, metrics, save

# Same VM clock for driver and target. The schedule delay uses Stopwatch at 1 GHz.
BIN = 1_000_000


def quantile(values, q):
    return sorted(values)[math.ceil(len(values) * q) - 1] if values else None


def schedule(path, received, hz, seconds, accepted):
    sent, done, delay, timeline = Counter(), Counter(), [], []
    first, last = None, 0
    count = 0
    with path.open("rb") as stream:
        while chunk := stream.read(24 * 8192):
            for start, finish, late in struct.iter_unpack("<qqq", chunk):
                if not start or (finish and finish < start):
                    raise ValueError(f"{path} missing or invalid timestamps")
                origin = start - late // 100 - count * 10_000_000 // hz
                if first is None:
                    first = origin
                if abs(origin - first) > BIN:
                    raise ValueError("Check clock drift and Stopwatch.Frequency")
                last = max(last, start)
                sent[start // BIN] += 1
                if finish:
                    done[finish // BIN] += 1
                delay.append(late / 1e6)
                count += 1
    if sum(done.values()) != accepted or count != hz * seconds:
        raise ValueError(f"{path} inconsistent send or acceptance count")
    due_end = first + seconds * 10_000_000
    arrivals = Counter({int(k): v for k, v in received.items()})
    issued = completed = delivered = peak = peak_accepted = 0
    start_tick = first // BIN
    outstanding = []
    for i in range(start_tick, max(max(sent), max(done, default=0), max(arrivals, default=0)) + 1):
        issued += sent[i]
        completed += done[i]
        delivered += arrivals[i]
        pending = issued - delivered
        outstanding.append(pending)
        peak = max(peak, pending)
        peak_accepted = max(peak_accepted, completed - delivered)
        if (i - start_tick + 1) % (100 if seconds >= 60 else 10) == 0:
            timeline.append(dict(second=(i - start_tick + 1) / 10, sent=issued, accepted=completed,
                                 arrivals=delivered, outstanding=pending, responses_minus_arrivals=completed - delivered))

    def median_at(frac):
        index = int(seconds * 10 * frac)
        w = min(50, seconds)
        return statistics.median(outstanding[max(0, index - w):index])

    return dict(requested_s=hz, duration_s=seconds, sent=count,
                sent_s=count / ((last - first) / 1e7 + 1 / hz), late_P50_ms=quantile(delay, .5),
                late_P99_ms=quantile(delay, .99), late_max_ms=max(delay), overrun_ms=max(0, last - due_end) / 1e4,
                peak_outstanding=peak, peak_responses_minus_arrivals=peak_accepted,
                pending_25=median_at(.25), pending_50=median_at(.5), pending_75=median_at(.75),
                pending_100=median_at(1), sent_by_deadline=sum(v for i, v in sent.items() if i < due_end // BIN),
                arrivals_by_deadline=sum(v for i, v in arrivals.items() if i < due_end // BIN)), timeline


def process(root):
    folder = root / "workload"
    name, platform, size, mode, plan = (root / "plan").read_text().split()
    samples = list(metrics(folder))
    log = (folder / "workload.log").read_text()
    for i, step in enumerate(plan.split(","), 1):
        tag = dict(run=name, platform=platform, wal_KiB=int(size), binary=mode, part=i, step=step)
        prefix = folder / f"part-{i:02}"
        if step.startswith("idle"):
            continue
        r = json.loads(prefix.with_suffix(".json").read_text())
        result = measurement(r, samples)
        delivery = r.get("AsyncDelivery") or r["Delivery"]
        if sum(delivery["Received"].values()) != delivery["Count"]:
            raise ValueError("Arrival bins do not reconcile")
        bins = []
        if step[0].isdigit():
            hz, seconds = map(int, step.split("x"))
            if not any(row.startswith(f"SlotSchedule {hz} {hz * seconds} ") and row.endswith(" 1000000000")
                       for row in log.splitlines()):
                raise ValueError("Incomplete schedule")
            extra, bins = schedule(prefix.with_suffix(".ticks"), delivery["Received"], hz, seconds, result["ok"])
            result.update(extra)
        yield dict(**tag, **result), [dict(**tag, **b) for b in bins]


if __name__ == "__main__":
    data, windows = [], []
    for folder in sys.argv[2:]:
        for stats, bins in process(Path(folder)):
            data.append(stats)
            windows.extend(bins)
    save(Path(sys.argv[1]) / "rates.csv", data)
    save(Path(sys.argv[1]) / "progress.csv", windows)
