"""Cross-check process lifetimes, published paths and independent control evidence."""
import csv
import json
from pathlib import Path
import runpy
import sys

root, out = map(Path, sys.argv[1:3])
read_paths = runpy.run_path(".bin/queue_depth.py")["publications"]


def read(name):
    with (out / (name + ".csv")).open() as stream:
        return list(csv.DictReader(stream))


def require(condition, label):
    if not condition:
        raise ValueError(label)


def playback(batch):
    # Reconstruct the frozen policy independently from published events.
    low = skipped = 0
    sequential = started = False
    for s in batch:
        choice = s["choice"]
        if choice in ("Small", "NoSource", "Unsupported"):
            require(s["path"] == "B" and s["outcome"] == "Unchanged", s)
            continue
        if sequential and skipped < 7:
            require(choice == "Sequential" and s["path"] == "B" and s["outcome"] == "Unchanged", s)
            skipped += 1
            continue
        expected = "PeriodicProbe" if sequential else "Continue" if started else "FirstProbe"
        require(choice == expected, s)
        skipped = 0
        started = True
        outcome = "Unchanged"
        if not s["cloned"]:
            require(s["path"] == "B" and s["attempted"], s)
            sequential, low, outcome = True, 0, "CloneFailed"
        elif s["compared_B"] < 65536:
            outcome = "Insufficient"
        elif sequential:
            if 10 * s["reused_B"] > 3 * s["compared_B"]:
                sequential, outcome = False, "Resume"
        elif 10 * s["reused_B"] >= s["compared_B"]:
            low = 0
        elif low:
            sequential, low, outcome = True, 0, "FallBack"
        else:
            low, outcome = 1, "FirstLow"
        require(outcome == s["outcome"], s)


capacity = read("capacity")
require(len(capacity) == 20, "expected 20 completed roles")
for row in capacity:
    run = root / row["run"]
    data = json.loads((run / "feature-results.json").read_text())
    require(all(int(row[key]) == 1_000_000 for key in ("count", "received")), run)
    require(not any(int(row[key]) for key in ("missing", "invalid", "duplicate")), run)
    require(data["Integrity"] and row["size"] == "128" and row["wal"] == "native", run)
    for field in ("full", "restored", "checkpoint", "release-ready", "drained"):
        if field not in data:
            continue
        for i, n in enumerate(data[field]["nodes"]):
            require(n["pid"] == n["slimdata_process_id"] and n["gateway"] == 30121+i, run)
            require(n["slimfaas_function_queue_ready_items"] == (0 if field == "drained" else 1_000_000), run)
            require(not n["slimfaas_function_queue_in_flight_items"] and
                    not n["slimfaas_function_queue_retry_pending_items"], run)
            require(data[field]["disk"][i]["chunk"] == 16384, run)
    with (run / "cluster.log").open(errors="replace") as records:
        events = list(read_paths(records, data))
    pids = {r["pid"] for r in events}
    require(len(pids) == 6 and len(events) == data["traced_publications"], run)
    for pid in pids:
        batch = [s for s in events if s["pid"] == pid]
        if data["mode"] == "E":
            playback(batch)
        if data["mode"] == "D":
            require(sum(s["writes"] for s in batch) > 0, run)
        if data["mode"] in ("C", "E") and batch[0]["generation"] == "drained":
            require(not sum(s["reused_B"] for s in batch), run)
    if row["profile"] == "mixed":
        stream = [json.loads(s) for s in (run / "streams.jsonl").read_text().splitlines()]
        snap = next(s for s in stream if s["phase"] == "snapshot")
        require(all(min(p) >= 0 for p in snap["offsets"]) and len(snap["offsets"]) == 3, run)
        for i, index in enumerate(snap["after"]):
            require(index > snap["before"][i] and any(s["node"] == i and s["index"] == index
                                                        and s["generation"] == "checkpoint" for s in events), run)
for r in read("streams"):
    require((r["published"], r["final_lag"], r["retained"], r["expired"]) == ("4", "0", "3", "1"), r)
    if r["function"] == "depth-callback":
        require(r["callback"] == r["late"] == "204" and r["deferred"] == "1", r)
    require(int(r["completed"]) == 4 + int(r["retryable"]), r)
for r in read("http"):
    require(r["count"] == r["ok"] and not int(r["failed"]), r)
for r in read("slots"):
    require(float(r["busy"]) == float(r["blocks"]) == 0, r)
for r in read("space"):
    require(min(float(r[k]) for k in ("local_min_B", "vm_min_B")) > 80_000_000_000, r)
for r in read("controls"):
    require(r["integrity"] == "True" and int(r["failures"]) == 0 and int(r["count"]) == 12000, r)
require(len(read("controls")) == 20 and len(read("streams")) == 30, "coverage")
print("Checked all 20 depth roles, control blocks, pending Stream publications and adaptive transitions.")
