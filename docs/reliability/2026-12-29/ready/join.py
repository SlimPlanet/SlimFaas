"""Join a single-host diagnostic matrix by producer request ID and Raft index."""
from bisect import bisect_right
from collections import Counter
import csv
from dataclasses import dataclass
from pathlib import Path
from statistics import median
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "account"))
from audit import audit, entry_counts, read_probe, require, windows


@dataclass
class Batch:
    end: int
    left: int
    size: int
    items: list
    sequence: int = 0
    start: int = 0
    sent: int = 0
    payload: int = 0
    ack: int = 0
    retries: int = 0


class Producer:
    def __init__(self, events):
        self.by_id = {}
        self.drains = []
        self.arrivals = []
        self.pushes = []
        self.batches = []
        current = None
        for _, tag, _, count, size, fields in events:
            if tag == "drain":
                require(current is None or current.ack, "Overlapping requests")
                end, left, raw = fields
                items = [tuple(map(int, item.split(":"))) for item in raw.rstrip("|").split("|")]
                require(len(items) == count and count in range(1, 513), "Invalid producer count")
                current = Batch(int(end), int(left), size, items)
                for stamp, kind in items:
                    require((not self.arrivals or stamp >= self.arrivals[-1]) and stamp <= current.end,
                            "Producer clock or FIFO violation")
                    self.arrivals.append(stamp)
                    if kind == 5:
                        self.pushes.append(stamp)
                self.drains.append(current.end)
                self.batches.append(current)
            elif tag == "sealed":
                key, start, sent, hz, n = fields
                require(current and not current.sent and key and key not in self.by_id, "Repeated seal")
                require(count == len(self.batches) and len(current.items) == int(n), "Producer discontinuity")
                require(int(hz) == 10**9 and current.end <= int(start) <= int(sent), "Unexpected clock")
                current.start, current.sent, current.payload, current.sequence = int(start), int(sent), size, count
                self.by_id[key] = current
            elif tag == "ack":
                key, timestamp = fields
                require(self.by_id.get(key) is current and current and current.sequence == count and
                        not current.ack and current.sent <= int(timestamp), "Ack mismatch")
                current.ack, current.retries = int(timestamp), size

    def pending(self, at):
        # The next FIFO drain contains all pending work when no limit was hit.
        i = bisect_right(self.drains, at)
        if i >= len(self.batches):
            return None, [], False
        following = self.batches[i]
        require(not following.left, "Incomplete drain in observation")
        return following, [kind for stamp, kind in following.items if stamp <= at], bool(
            i and self.batches[i - 1].ack > at)

    def additional(self, batch, until):
        def count(timestamps):
            return bisect_right(timestamps, until) - bisect_right(timestamps, batch.end)
        return count(self.arrivals), count(self.pushes)


def measure(probes, start, end):
    totals, _, _, _ = entry_counts([p[1] for p in probes], start, end)
    producers = [Producer(p[0]) for p in probes]
    by_id = {key: p for p in producers for key in p.by_id}
    require(len(by_id) == sum(len(p.by_id) for p in producers), "Ambiguous producer")
    selections = {}
    for events, _, _ in probes:
        for event in events:
            if event[1] == "select":
                key = event[5][-1]
                require(key not in selections, "Repeated leader selection")
                selections[key] = event

    counts = Counter()
    seen = set()
    wait_us, seal_us, sizes = [], [], []
    for local, (_, entries, _) in enumerate(probes):
        for applied, _, _, _, _, args in entries.values():
            if not start <= applied < end or args[2] != "1":
                continue
            keys = args[9].split("|")
            _, _, _, n, payload, fields = selections[args[9]]
            begin, selected, initial, ready, left = map(int, fields[:-1])
            require(0 < initial <= ready <= n == len(keys) == int(args[3]) <= 16, "Leader count mismatch")
            require(begin <= selected and payload <= 15 * 2**20, "Leader clock or byte cap")
            wait_us.append((selected - begin) / 1000)
            counts.update(entries=1, initial=initial, ready=ready, requests=n, left=left,
                          grew=int(n > initial), after_ready=n - ready, at_limit=int(n == 16))
            for label, when in (("open", begin), ("close", selected)):
                pending = [producer.pending(when) for producer in producers]
                pushes = sum(items.count(5) for _, items, _ in pending)
                blocked = sum(items.count(5) for _, items, busy in pending if busy)
                counts[label + "_multiple"] += int(pushes >= 2)
                counts[label + "_same_producer"] += int(any(items.count(5) >= 2 for _, items, _ in pending))
                counts[label + "_pushes"] += pushes
                counts[label + "_blocked"] += blocked
                if label == "open":
                    for j, (following, items, busy) in enumerate(pending):
                        prefix = "local_" if j == local else "remote_"
                        joined = any(producers[j].by_id.get(key) is following for key in keys) if following else False
                        missed = bool(items and not busy and not joined)
                        counts[prefix + "free"] += int(bool(items) and not busy)
                        counts[prefix + "miss"] += int(missed)
                        counts[prefix + "miss_pushes"] += items.count(5) if missed else 0
                        counts[prefix + "multi"] += int(missed and items.count(5) >= 2)
                        counts[prefix + "full_request"] += int(missed and len(items) == len(following.items))
            require(len(set(keys)) == n and seen.isdisjoint(keys), "Request reused")
            seen.update(keys)
            require(sum(by_id[key].by_id[key].payload for key in keys) == payload, "Payload changed")
            entry_pushes = 0
            for key in keys:
                producer = by_id[key]
                batch = producer.by_id[key]
                require(batch.sent <= selected <= batch.ack and batch.retries == 0, "Retry or clock mismatch")
                seal_us.append((batch.start - batch.end) / 1000)
                sizes.append(batch.size)
                late, late_push = producer.additional(batch, batch.start)
                through_send, _ = producer.additional(batch, batch.sent)
                pushes = sum(kind == 5 for _, kind in batch.items)
                entry_pushes += pushes
                counts.update(operations=len(batch.items), pushes=pushes, producer_left=batch.left,
                              push_requests=int(pushes > 0), multi_push_requests=int(pushes >= 2),
                              late=late, late_push=late_push, late_batches=int(late > 0),
                              through_send=through_send, full=int(len(batch.items) == 512))
            counts["push_entries"] += int(entry_pushes > 0)
            counts["multi_push_entries"] += int(entry_pushes >= 2)
    for field in ("entries", "operations", "requests", "pushes"):
        require(counts[field] == totals["push" if field == "pushes" else field], "Unmatched " + field)
    return dict(counts, max_estimated_bytes=max(sizes), median_to_seal_us=round(median(seal_us), 3),
                median_selection_us=round(median(wait_us), 3))


def run(campaign, output):
    audit(campaign, output)
    paths = sorted((campaign.parent / (campaign.name + "-probes")).glob("node-*.csv"),
                   key=lambda f: int(f.stem.split("-")[-1]))
    rows = []
    for i, folder in enumerate(sorted(campaign.glob("http-attempt-*/[1-4]-*/workload"))):
        probes = [read_probe(p) for p in paths[3 * i:3 * i + 3]]
        require(len(probes) == 3, "Missing node")
        for mode, start, end, *_ in windows(folder, False):
            rows.append(dict(campaign=campaign.name, block=folder.parent.parent.name.rsplit("-", 1)[-1],
                             role=folder.parent.name, mode=mode, **measure(probes, start, end)))
    with (output / "ready.csv").open("w") as stream:
        writer = csv.DictWriter(stream, fieldnames=list(rows[0]), lineterminator="\n")
        writer.writeheader()
        writer.writerows(rows)


if __name__ == "__main__":
    run(Path(sys.argv[1]), Path(sys.argv[2]))
