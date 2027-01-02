"""Check payloads, worker shares and per-replica queue depth from the repeated fixtures."""
from collections import Counter, defaultdict
from pathlib import Path
import hashlib
import json
import statistics
import sys
from review import save


def reconcile(folder, expected, function, run=None):
    if not expected or len(set(expected.values())) != len(expected) or None in expected.values():
        raise ValueError("Invalid queue identifiers")
    digest = hashlib.sha256(b'{"input":10,"stream":true}').hexdigest()
    seen, totals = defaultdict(list), []
    for path in sorted((folder / "receipts").glob("*.jsonl")):
        total = 0
        with path.open() as stream:
            for line in stream:
                r = json.loads(line)
                if run and ("warmup" in r["id"] or not r["id"].startswith(run + "-")):
                    continue
                actual = digest if run else r["expected_sha256"]
                if r["element_id"] != expected[r["id"]] or r["function"] != function or r["sha256"] != actual:
                    raise ValueError("Mismatched receipt")
                seen[r["id"]].append(r["event"])
                total += int(r["event"] == "completed")
        totals.append(total)
    if set(seen) != set(expected) or not all(v == ["started", "completed"] for v in seen.values()):
        raise ValueError("Incomplete, duplicate or reordered receipt sequence")
    return totals


def stream_tail(samples, endpoint):
    values = [s["FirstByte"] for s in samples if endpoint in s["Route"]]
    if not values or any(t is None or t < 0 for t in values):
        raise ValueError("Missing or invalid TTFB")
    return statistics.quantiles(values, n=100, method="inclusive")[-1]


def admission(folder):
    for path in sorted(folder.glob("*/admission.json")):
        mode, role, variant = path.parent.name.split("-")
        r = json.loads(path.read_text())
        if not r["Integrity"] or r["Failures"]:
            raise ValueError("Admission check failed")
        if sorted(Counter(s["Route"] for s in r["Samples"]).values()) != [r["Count"] // 4] * 4:
            raise ValueError("Unexpected mix")
        expected = {r["Run"] + "-" + str(s["Id"]): s["QueueId"] for s in r["Samples"] if s["Status"] == 202}
        if len(expected) != r["Count"] // 4:
            raise ValueError("Missing or repeated producer ID")
        shares = reconcile(path.parent, expected, "fibonacci2", r["Run"])
        if len(shares) != 3:
            raise ValueError("Missing worker")
        yield dict(mode=mode, role=role, wal_KiB=16 if variant == "ref" else 64,
                   count=r["Count"], failures=r["Failures"], matched=len(expected),
                   rps=r["RequestsPerSecond"], p99_ms=r["P99Ms"], ttfb_p99_ms=r["TtfbP99Ms"],
                   sse_p99_ms=stream_tail(r["Samples"], "/tour/events"),
                   chat_p99_ms=stream_tail(r["Samples"], "/chat/completions"),
                   cpu_ms=r["Resources"]["CpuMillisecondsPerMessage"],
                   peak_MiB=r["Resources"]["PeakWorkingSetBytes"] / 2**20,
                   **{f"worker{i}": n for i, n in enumerate(sorted(shares))},
                   jain=sum(shares)**2 / (3 * sum(n**2 for n in shares)))


def depths(folder):
    rows = defaultdict(list)
    identities = set()
    for line in (folder / "samples.jsonl").read_text().splitlines():
        r = json.loads(line)
        rows[r["index"]].append(r)
        identities.add(tuple(n["process_start_time_seconds"] for n in r["nodes"]))
    if len(identities) != 1 or set(rows) != set(range(31)):
        raise ValueError("Process restart or absent cycle")
    for i, items in rows.items():
        target = items[0]["target"]
        if i and target != (1000, 5500, 10000)[(i - 1) % 3]:
            raise ValueError("Unexpected depth")

        def depth(row):
            return [n["slimdata_state_queue_items"] for n in row["nodes"]]

        def size(row, field):
            return sum(n["slimdata_process_" + field + "_bytes"] for n in row["nodes"]) / 2**20

        full = next(r for r in items if depth(r) == [target] * 3)
        if depth(items[-1]) != [0] * 3:
            raise ValueError("Residual queue")
        row = dict(cycle=i, target=target, at_depth_MiB=size(full, "working_set"),
                   peak_MiB=max(size(r, "working_set") for r in items),
                   cool_MiB=size(items[-1], "working_set"), heap_MiB=size(items[-1], "managed_heap"))
        if i:
            directory = folder / f"run-{i:02}-{target}"
            report = json.loads((directory / "feature-results.json").read_text())
            expected = {s["Id"]: s["QueueId"] for s in report["Samples"]}
            if not report["Integrity"] or len(expected) != target:
                raise ValueError("Failed receipt check")
            counts = reconcile(directory, expected, "chaos")
            row.update(completed=sum(counts), drain_s=report["DrainSeconds"],
                       completion_s=report["CompletionWindowSeconds"])
        yield row


if __name__ == "__main__":
    root, out = map(Path, sys.argv[1:])
    roles = list(admission(root / "admit64"))
    if len(roles) != 16:
        raise ValueError("Incomplete admission campaign")
    save(out / "admission.csv", roles)
    save(out / "cycles.csv", list(depths(root / "depths64")))
