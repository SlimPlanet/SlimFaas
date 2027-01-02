"""Retain the time course when no final latency report is available."""
from pathlib import Path
import sys
from review import metrics, save


def samples(root):
    start = None
    peak = 0
    for t, nodes in metrics(root / "workload"):
        if start is None:
            start = t
        queue = [n["state_queue_items"] for n in nodes]
        peak = max(peak, max(queue))
        yield dict(offset_s=t - start, queue_min=min(queue), queue_max=max(queue), peak=peak,
                   leases=sum(n["raft_has_leader_lease"] for n in nodes),
                   committed_MiB=sum(n["gc_last_collection_memory_committed_size"] for n in nodes) / 2**20,
                   snapshot_MiB=max(n["snapshot_last_size_bytes"] for n in nodes) / 2**20,
                   snapshot_ms=max(n["snapshot_last_duration_milliseconds"] for n in nodes),
                   active=sum(n["snapshot_in_progress"] for n in nodes),
                   wal_MiB=sum(n["wal_bytes_since_snapshot"] for n in nodes) / 2**20)


if __name__ == "__main__":
    data = list(samples(Path(sys.argv[1])))
    subset = data[::30] + [max(data, key=lambda x: x["queue_max"]), data[-1]]
    save(Path(sys.argv[2]), sorted(subset, key=lambda r: r["offset_s"]))
