"""Aggregate completed queue-depth roles without loading per-message records in RAM."""
import csv
from collections import Counter
import hashlib
import json
from pathlib import Path
import sys


def load(file):
    return json.loads(file.read_text())


def sha(file):
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def samples(path):
    with path.open() as stream:
        for line in stream:
            yield json.loads(line)


def guard(path):
    result = {}
    for item in samples(path):
        for path, (available, inodes) in item["volumes"].items():
            scope = "vm" if path == "vm" else "local"
            result.setdefault(scope + "_before_B", available)
            for name, value in (("min_B", available), ("min_inodes", inodes)):
                if value is not None:
                    field = scope + "_" + name
                    result[field] = min(result.get(field, value), value)
        for key, (available, swap) in item["memory"].items():
            result[key + "_available_B"] = min(result.get(key + "_available_B", available), available)
            result[key + "_swap_B"] = max(result.get(key + "_swap_B", 0), swap)
    return result


def arrivals(run, count, restored):
    # Upper edge of 10 ms bins from the last full barrier, not producer latency.
    # Both times come from the same clock, including within a Linux container.
    bins = Counter()
    for path in (run / "receipts").glob("receipts-*.jsonl"):
        for item in samples(path):
            elapsed = item["utc"] - restored
            if not 0 <= elapsed <= 3 * 7200 + 180:
                raise ValueError(f"{run.name} delivery outside campaign")
            bins[int(elapsed * 100) + 1] += 1
    result = {}
    seen = 0
    for end, length in sorted(bins.items()):
        seen += length
        for p in (50, 95, 99):
            if seen * 100 >= p * count:
                result.setdefault(f"after_restore_p{p}_s", end / 100)
    if seen != count:
        raise ValueError(f"{run.name} receipt count")
    return result


def summarize(run, report):
    count = report["messages"]
    accepted = report["received"]
    if (count != accepted or not report["Integrity"] or
            any(report[k] for k in ("invalid", "duplicate", "missing"))):
        raise ValueError(f"{run.name} failed integrity checks")
    inputs = load(run / "inputs.json")
    args = inputs["args"]
    row = dict(run=run.name, count=count, size=report["size"], mixed=report["mixed"],
               incremental="--incremental" in args, adaptive="--adaptive-high-bytes" in args,
               wal="64KiB" if "--wal-chunk-bytes" in args else "native",
               runtime=next(iter(inputs["hashes"].values())), driver=list(inputs["hashes"].values())[1],
               accepted_sha=sha(run / "accepted.csv"), received=accepted,
               missing=report["missing"], invalid=report["invalid"], duplicate=report["duplicate"])
    for field in ("fill_s", "restart_s", "drain_s"):
        row[field] = report[field]
    row["accepted_s"] = round(count / report["fill_s"], 3)
    row["drained_s"] = round(count / report["drain_s"], 3)
    for p, ms in zip((50, 95, 99), report["http_ms"], strict=True):
        row[f"http_p{p}_ms"] = ms
    for phase in ("full", "restored", "drained"):
        target = 0 if phase == "drained" else count
        nodes = report[phase]["nodes"]
        if len(nodes) != 3 or any(
                n["slimdata_state_queue_items"] != target or n["slimfaas_function_queue_ready_items"] != target
                or n["slimfaas_function_queue_in_flight_items"] or n["slimfaas_function_queue_retry_pending_items"]
                for n in nodes):
            raise ValueError(f"Bad depth for {run.name} at {phase}")
    if any(n["files"] for n in report["drained"]["disk"]):
        raise ValueError("File cleanup incomplete")
    row.update(arrivals(run, count, report["restored"]["time"]))
    return row


def nodes(run, report):
    for start, end in (("empty", "full"), ("restored", "drained")):
        track = [{"rss_B": 0, "heap_B": 0, "age_s": 0} for _ in range(3)]
        for sample in samples(run / "samples.jsonl"):
            if not report[start]["time"] - .2 <= sample["time"] <= report[end]["time"]:
                continue
            for peak, n in zip(track, sample["nodes"], strict=True):
                peak["rss_B"] = max(peak["rss_B"], int(n["process_working_set_bytes"]))
                peak["heap_B"] = max(peak["heap_B"], int(n["slimdata_process_managed_heap_bytes"]))
                if "slimdata_state_queue_head_age_seconds" in n:
                    peak["age_s"] = max(peak["age_s"], n["slimdata_state_queue_head_age_seconds"])
        for i, peak in enumerate(track):
            a, b = [report[p]["nodes"][i] for p in (start, end)]
            if a["process_start_time_seconds"] != b["process_start_time_seconds"]:
                raise ValueError("Node restarted during measurement")
            if "slimdata_state_queue_head_age_seconds" not in b:
                peak["age_s"] = None
            delta = lambda key: b[key] - a[key] if b.get(key) is not None and a.get(key) is not None else None
            n = report["messages"]
            alloc = delta("slimdata_process_allocated_bytes_total")
            row = dict(run=run.name, node=i, window=end, **peak,
                       start_rss_B=int(a["process_working_set_bytes"]),
                       start_heap_B=int(a["slimdata_process_managed_heap_bytes"]),
                       start_depth=int(a["slimdata_state_queue_items"]),
                       end_rss_B=int(b["process_working_set_bytes"]),
                       wal_since_snapshot_B=b.get("slimdata_wal_bytes_since_snapshot"),
                       cpu_ms_op=round(delta("process_cpu_seconds_total") * 1000 / n, 5),
                       allocated_B_op=None if alloc is None else round(alloc / n, 2),
                       write_B=delta("kernel_write_bytes"),
                       depth=int(b["slimdata_state_queue_items"]),
                       payload_B=int(b["slimdata_state_payload_bytes"]),
                       disk_B=report[end]["disk"][i]["allocated"],
                       snapshot_B=report[end]["disk"][i]["snapshots"],
                       files=report[end]["disk"][i]["files"])
            for field in ("capture_seconds", "serialize_seconds", "flush_seconds", "publish_seconds",
                          "wait_seconds", "published_bytes", "reused_bytes", "published"):
                value = delta(f"slimdata_snapshot_{field}_total")
                row[field] = round(value, 7) if value is not None else None
            row["restore_seconds"] = b.get("slimdata_snapshot_restore_seconds_total")
            yield row


def export(root, out):
    out.mkdir(parents=True, exist_ok=True)
    records = {"rates": [], "nodes": [], "space": []}
    for path in sorted([*root.glob("*/inputs.json"), *root.glob("*/result/inputs.json")]):
        run = path.parent
        if not (run / "guard.jsonl").exists():
            continue
        passed = load(run / "status.json")["passed"] and not (run / "INCOMPLETE").exists()
        linux = run.name == "result"
        name = run.parent.name if linux else run.name
        path = root / ("watch-" + name) / "host.jsonl" if linux else run / "guard.jsonl"
        if linux and (path.parent / "INCOMPLETE").exists():
            passed = False
        records["space"].append(dict(run=name, passed=passed, **guard(path)))
        if not passed:
            continue
        report = load(run / "feature-results.json")
        records["rates"].append(summarize(run, report) | {"run": name})
        records["nodes"].extend(row | {"run": name} for row in nodes(run, report))
    for label, rows in records.items():
        fields = dict.fromkeys(k for row in rows for k in row)
        with (out / (label + ".csv")).open("w", newline="") as stream:
            writer = csv.DictWriter(stream, fieldnames=fields, lineterminator="\n")
            writer.writeheader()
            writer.writerows(rows)


if __name__ == "__main__":
    export(Path(sys.argv[1]), Path(sys.argv[2]))
