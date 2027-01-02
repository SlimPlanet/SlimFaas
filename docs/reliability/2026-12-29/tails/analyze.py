"""Join the native-local C64 trace to measured requests. Requires Python 3.11+."""
import argparse
import csv
import gzip
import json
import math
import subprocess
from bisect import bisect_right
from collections import Counter, defaultdict
from pathlib import Path
from statistics import mean

# Native-local only. All processes must share the same monotonic clock.
FREQUENCY = 1_000_000_000
MS = FREQUENCY / 1000


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


def unique(mapping, key, value):
    require(key not in mapping, f"Repeated observation: {key}")
    mapping[key] = value


def percentile(values, p):
    values = sorted(values)
    rank = (len(values) - 1) * p
    left = int(rank)
    return values[left] + (values[math.ceil(rank)] - values[left]) * (rank - left)


def journal_lines(path):
    if path.suffix == ".zst":
        with subprocess.Popen(["zstd", "-dcq", path], stdout=subprocess.PIPE) as process:
            yield from process.stdout
            require(process.wait() == 0, f"Corrupt journal: {path}")
    else:
        with path.open("rb") as stream:
            yield from stream


def measurements(folder, concurrency=64, request_ids=None):
    result = json.loads((folder / "results.json").read_bytes())
    run, = (r for r in result["LatencyRuns"] if r["Mode"] == "async")
    require((run["PayloadBytes"], run["Concurrency"], run["Repetition"]) == (4096, concurrency, 1),
            f"Expected one 4 KiB C{concurrency} repetition")
    require(not (run["Failed"] or run["AsyncMissing"] or run["AsyncDuplicates"])
            and run["Completed"] == run["AsyncDelivery"]["UniqueCount"], "Delivery gap")
    samples = {}
    with gzip.open(folder / "latency-samples.csv.gz", "rt") as stream:
        for row in csv.DictReader(stream):
            if row["mode"] == "async":
                require(row["success"] == "true" and row["request_id"], "Invalid sample")
                unique(samples, row["request_id"], float(row["latency_ms"]))
    require(len(samples) == run["Completed"], "Incomplete sample set")
    p99 = percentile(samples.values(), .99)
    require(abs(run["P99Milliseconds"] - p99) < .000001, "p99 mismatch")

    exchanges = defaultdict(dict)
    for path in (folder / "requests").glob("requests-*.jsonl*"):
        for line in journal_lines(path):
            if b"/async-function/benchmark-latency/" not in line:
                continue
            entry = json.loads(line)
            if entry["Id"] in samples:
                require(entry["MonotonicFrequency"] == FREQUENCY, "Incompatible driver clock")
                unique(exchanges[entry["Id"]], entry["Stage"], entry)
    requests = {}
    for key, latency in samples.items():
        events = exchanges[key]
        require(events.keys() == {"intent", "response-headers"}, f"Incomplete exchange: {key}")
        intent, response = events["intent"], events["response-headers"]
        require(response["Status"] == 202 and response["QueueElementId"]
                and intent["BodyBytes"] == 4096 and intent["Sha256"]
                and all(intent[k] == response[k] for k in ("Writer", "Exchange", "Sha256", "Uri")),
                f"Invalid exchange: {key}")
        unique(requests, response["QueueElementId"],
               (latency, intent["MonotonicTimestamp"], response["MonotonicTimestamp"]))
        if request_ids is not None:
            unique(request_ids, response["QueueElementId"], key)
    return p99, requests


def read_nodes(files, end=0, storage=None, slots=None, coverage=None):
    events = defaultdict(dict)
    sequences = {}
    snapshots = []
    for path in files:
        node = path.stem
        opened = None
        cycle = None
        with path.open() as stream:
            # Process shutdown can cut the final buffer. Keep the raw file.
            # Default to full HTTP coverage. Worker-only callers can request
            # the last timestamps to check leader and gateway paths separately.
            rows = csv.reader(line for line in stream if line.endswith("\n"))
            last = 0
            require(next(rows) == ["clock", str(FREQUENCY)], "Incompatible node clock")
            for stage, key, stamp, pause, *extra in rows:
                t = int(stamp)
                last = max(last, t)
                if stage == "slots" and slots is not None:
                    slots.append((t, node, *map(int, extra)))
                    continue
                # Worker transport IDs are empty with Trace disabled.
                if stage == "transport" and not key:
                    continue
                if stage == "scheduled":
                    require(cycle is None and storage is not None, "Unexpected snapshot")
                    cycle = dict(node=node, index=int(key), scheduled=t)
                    continue
                if stage == "synced":
                    require(cycle and cycle["index"] == int(key), "Mismatched snapshot")
                    creating, flushing, size = map(int, extra)
                    require(cycle["scheduled"] <= creating <= flushing <= t, "Snapshot clock")
                    cycle.update(creating=creating, flushing=flushing, synced=t, size=size)
                    continue
                if stage == "barrier":
                    require(cycle and cycle["index"] < int(key), "Unmatched snapshot barrier")
                    waiting = int(extra[0])
                    require(cycle["scheduled"] <= waiting <= t and cycle["synced"] <= t,
                            "Snapshot barrier clock")
                    storage.append(dict(**cycle, waiting=waiting, finished=t, next_index=int(key)))
                    cycle = None
                    continue
                if stage == "snapshot":
                    require(opened is None, "Overlapping snapshots")
                    opened = t
                elif stage == "persisted":
                    require(opened is not None and opened <= t, "Broken snapshot interval")
                    snapshots.append((opened, t, node))
                    opened = None
                else:
                    if stage == "send" and stage in events[key]:
                        # Leader discovery retries at startup are outside the timed cohort.
                        events[key]["retry"] = True
                        continue
                    unique(events[key], stage, (t, int(pause), node, extra))
                    if stage == "batch":
                        generation, producer, sequence = extra[:3]
                        unique(sequences, (generation, producer, int(sequence)), key)
        require(not cycle or cycle["scheduled"] > end, "Unfinished snapshot during load")
        if coverage is None:
            require(last >= end, f"Short process trace: {path}")
        else:
            coverage[node] = last
        require(opened is None or opened > end, "Unclosed snapshot during load")
    return events, sequences, snapshots


def decompose(latency, intent, ingress, queued, previous_end, batch, send,
              pending, window, ready, replicating, apply, applied, returned, validated, accepted, headers):
    # A producer may be occupied when the push arrives. A later producer can
    # join an open leader window. Intersect both waits with the request.
    boundaries = dict(to_gateway=intent, admission=ingress, previous=queued,
                      local=max(queued, previous_end), encode=batch, to_leader=send,
                      leader_queue=pending, coalesce=max(window, pending), prepare=ready,
                      raft=replicating, apply=apply, completion=applied, response=returned,
                      continuation=validated, to_driver=accepted, end=headers)
    stamps = list(boundaries.values())
    require(stamps == sorted(stamps) and window <= ready, f"Out of order: {boundaries}")
    stages = {name: (b - a) / MS for name, a, b in zip(boundaries, stamps, stamps[1:])}
    stages["driver"] = latency - (headers - intent) / MS
    require(stages["driver"] >= -.0001, "Driver duration shorter than exchange")
    return stages


def overlap(a, b, x, y):
    return max(0, min(b, y) - max(a, x)) / MS


def raft_entries(events):
    entries = {}
    for batch in events.values():
        if "applied" not in batch:
            continue
        applied, _, node, info = batch["applied"]
        start, apply, index, term = map(int, info[:4])
        require(info[4:] == ["False", "False"] and start <= apply <= applied and start > 0,
                f"Invalid or duplicate application at {index}")
        key = term, index
        entry = (start, apply, applied, node)
        if key in entries:
            require(entries[key] == entry, f"Conflicting entry: {key}")
        entries[key] = entry
    return entries


def join(requests, events, sequences, snapshots, storage=None):
    min_intent = min(t for _, t, _ in requests.values())
    entries = raft_entries(events)
    intervals = sorted((start, apply, key) for key, (start, apply, _, _) in entries.items())
    ends = [end for _, end, _ in intervals]
    require(all(end <= start for end, (start, _, _) in zip(ends, intervals[1:])),
            "Overlapping coordinator replications")
    for key, (latency, intent, headers) in requests.items():
        element = events[key]
        queued, _, gateway, _ = element["queued"]
        batch, _, _, (batch_id,) = element["member"]
        request = events[batch_id]
        require("retry" not in request, f"Retried measured producer batch: {batch_id}")
        begin, _, producer_node, details = request["batch"]
        generation, producer, sequence, size, pushes, pops, callbacks = details
        previous = events[sequences[generation, producer, int(sequence) - 1]]
        require("retry" not in previous, "Previous producer batch retried")
        previous_end = previous["validated"][0]
        ready, gc0, leader, info = request["ready"]
        pending, window, count, byte_count = map(int, info)
        applied, _, _, application = request["applied"]
        replicating, apply, index, term = map(int, application[:4])
        returned, gc1, _, _ = request["returned"]
        reserved, _, _, (pop_id,) = element["reserved"]
        pop = events[pop_id]
        pop_index = int(pop["applied"][3][2])
        require("retry" not in pop and leader == pop["applied"][2]
                and int(pop["applied"][3][3]) == term, "Reservation changed term or retried")
        require(gateway == producer_node == request["validated"][2] == element["accepted"][2]
                and leader == request["applied"][2] == request["returned"][2]
                and batch == begin and int(pushes) > 0 and reserved == pop["applied"][0]
                and pop_index >= index and reserved >= applied, f"Broken producer or pop link: {key}")
        stages = decompose(latency, intent, element["ingress"][0], queued, previous_end,
                           batch, request["send"][0], pending, window, ready, replicating, apply,
                           applied, returned, request["validated"][0], element["accepted"][0], headers)
        earlier = 0
        for i in range(bisect_right(ends, queued), len(intervals)):
            start, end, _ = intervals[i]
            if start >= replicating:
                break
            earlier += overlap(queued, max(previous_end, queued), start, end)
            earlier += overlap(pending, max(pending, window), start, end)
        io = {}
        if storage is not None:
            dispatch = element["transport"][0]
            require(dispatch >= reserved, f"Transport precedes reservation: {key}")
            own = [c for c in storage if c["node"] == leader]
            io = dict(dispatch=(dispatch - reserved) / MS,
                      sync_overlap=any(overlap(queued, applied, c["flushing"], c["synced"])
                                       for c in storage),
                      leader_barrier=sum(overlap(queued, applied, c["waiting"], c["finished"])
                                         for c in own),
                      own_barrier=sum(overlap(replicating, apply, c["waiting"], c["finished"])
                                      for c in own))
        yield dict(**io, http=latency, stages=stages, term=term, index=index,
                   committed=applied, reserved=reserved, batch=batch_id, count=count, bytes=byte_count, size=int(size),
                   pushes=int(pushes), pops=int(pops), callbacks=int(callbacks),
                   earlier_raft=earlier, leader_pause=(gc1 - gc0) / 10000,
                   snap=any(overlap(queued, applied, a, b) > 0 for a, b, _ in snapshots),
                   leader_snap=any(node == leader and overlap(replicating, apply, a, b) > 0
                                   for a, b, node in snapshots),
                   reserve=(reserved - applied) / MS, same=pop_index == index,
                   offset=(replicating - min_intent) / MS, local_leader=gateway == leader)


def summarize(rows, tag):
    stages = {name: mean(r["stages"][name] for r in rows) for name in rows[0]["stages"]}
    require(math.isclose(sum(stages.values()), mean(r["http"] for r in rows)), "Accounting mismatch")
    stats = {k: mean(r[k] for r in rows) for k in (
        "http", "count", "bytes", "size", "pushes", "pops", "callbacks", "earlier_raft",
        "leader_pause", "reserve")}
    if "dispatch" in rows[0]:
        stats.update({k: mean(r[k] for r in rows) for k in ("dispatch", "leader_barrier", "own_barrier")})
        stats["during_flush"] = sum(r["sync_overlap"] for r in rows)
    return dict(**tag, n=len(rows), batches=len({r["batch"] for r in rows}),
                entries=len({(r["term"], r["index"]) for r in rows}),
                max_shared=max(Counter((r["term"], r["index"]) for r in rows).values()),
                **stats, **stages, snapshots=sum(r["snap"] for r in rows),
                leader_snapshots=sum(r["leader_snap"] for r in rows),
                same_entry=sum(r["same"] for r in rows), local_leader=sum(r["local_leader"] for r in rows))


def backlog(rows):
    # All measured IDs, from first push application to last reservation.
    # Net same-entry pushes and pops before evaluating the peak.
    changes = Counter()
    for row in rows:
        changes[row["committed"]] += 1
        changes[row["reserved"]] -= 1
    current = peak = area = 0
    start = previous = min(changes)
    for t, change in sorted(changes.items()):
        area += current * (t - previous)
        previous = t
        current += change
        require(current >= 0, "Negative pending count")
        peak = max(peak, current)
    require(current == 0, "Unreserved IDs")
    stats = dict(n=len(rows), peak_pending=peak, mean_pending=area / max(previous - start, 1),
                 window_ms=(previous - start) / MS,
                 same_entry=sum(r["same"] for r in rows))
    for stage in ("reserve", "dispatch"):
        if stage in rows[0]:
            times = [r[stage] for r in rows]
            stats[stage + "_mean"] = mean(times)
            for p in (50, 95, 99):
                stats[f"{stage}_p{p}"] = percentile(times, p / 100)
    return stats


def write(path, rows):
    with path.open("w") as stream:
        writer = csv.DictWriter(stream, fieldnames=rows[0], lineterminator="\n")
        writer.writeheader()
        for row in rows:
            writer.writerow({k: round(v, 6) if isinstance(v, float) else v for k, v in row.items()})


def analyze(root, probes, output, storage_probe=False):
    output.mkdir(exist_ok=True)
    groups, tails, cycles, queues = [], [], [], []
    files = sorted(probes.glob("node-*.csv"), key=lambda p: int(p.stem.split("-")[-1]))
    folders = sorted(root.glob("http-attempt-*/[1-4]-*/workload"))
    require(folders and len(files) == len(folders) * 3, "Expected three fresh processes per role")
    for i, folder in enumerate(folders):
        tag = dict(block=folder.parents[1].name[-1], role=folder.parent.name)
        p99, requests = measurements(folder)
        nodes = files[3 * i:3 * i + 3]
        start = min(t for _, t, _ in requests.values())
        end = max(t for _, _, t in requests.values())
        storage = [] if storage_probe else None
        trace = read_nodes(nodes, end, storage)
        rows = list(join(requests, *trace, storage))
        if storage_probe:
            leaders = {v[2] for event in trace[0].values()
                       if (v := event.get("applied")) and start <= v[0] <= end}
            require(len(leaders) == 1, "Leader count during load")
            for c in storage:
                if c["scheduled"] < start or c["scheduled"] > end:
                    continue
                cycles.append(dict(**tag, node=nodes.index(probes / (c["node"] + ".csv")),
                                   leader=c["node"] in leaders, index=c["index"], next_index=c["next_index"],
                                   bytes=c["size"], offset=(c["scheduled"] - start) / MS,
                                   schedule=(c["creating"] - c["scheduled"]) / MS,
                                   create_write=(c["flushing"] - c["creating"]) / MS,
                                   flush=(c["synced"] - c["flushing"]) / MS,
                                   barrier=(c["finished"] - c["waiting"]) / MS,
                                   barrier_flush=overlap(c["waiting"], c["finished"], c["flushing"], c["synced"])))
        require(len(rows) == len(requests), "Missing request")
        queues.append(dict(**tag, **backlog(rows)))
        slow = [r for r in rows if r["http"] >= p99]
        fast = [r for r in rows if r["http"] < p99]
        print(tag, len(rows), p99, len(slow), flush=True)
        for label, cohort in (("below_p99", fast), ("at_or_above_p99", slow)):
            groups.append(summarize(cohort, dict(**tag, p99=p99, cohort=label)))
        by_entry = defaultdict(list)
        for row in slow:
            by_entry[row["term"], row["index"]].append(row)
        for (term, index), group in sorted(by_entry.items()):
            tails.append(summarize(group, dict(**tag, term=term, index=index, offset=group[0]["offset"])))
    if storage_probe:
        require(cycles, "No snapshot observations")
        write(output / "cycles.csv", cycles)
    write(output / "queues.csv", queues)
    write(output / "cohorts.csv", groups)
    write(output / "slow-entries.csv", tails)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for argument in ("campaign", "probes", "output"):
        parser.add_argument(argument, type=Path)
    parser.add_argument("--storage", action="store_true")
    args = parser.parse_args()
    analyze(args.campaign, args.probes, args.output, args.storage)
