"""Audit one fixed-rate matrix. Print and retain each role's actual load."""
import argparse
import csv
import json
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path
from statistics import mean

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tails"))
from analyze import FREQUENCY, MS, backlog, measurements, percentile, read_nodes, require, write


def schedule(folder, requests, ids):
    text = (folder / "workload.log").read_text()
    spec, = re.findall(r"^SlotSchedule (\d+) (\d+) (\d+) (\d+)$", text, re.M)
    rate, target, origin, frequency = map(int, spec)
    require(frequency == FREQUENCY and target == len(requests) == rate * 12,
            "Incomplete schedule or wrong clock")
    order = {k: int(v[:8]) for k, v in ids.items()}
    require(ids.keys() == requests.keys() and set(order.values()) == set(range(target)),
            "Missing or duplicate ordinal")
    send = [request[1] for request in requests.values()]
    lateness = [(requests[k][1] - origin - i * frequency // rate) / MS for k, i in order.items()]
    buckets = Counter((stamp - origin) // frequency for stamp in send)
    return dict(target_s=rate, dispatched_s=target * frequency / (max(send) - origin),
                first_s=buckets[0], min_interior_s=min(buckets[t] for t in range(1, 11)),
                max_interior_s=max(buckets[t] for t in range(1, 11)), last_s=buckets[11],
                spill=sum(n for t, n in buckets.items() if t >= 12),
                early=min(lateness), late_p50=percentile(lateness, .5),
                late_p99=percentile(lateness, .99), late_max=max(lateness))


def check_batch(batch, node):
    applied, _, leader, detail = batch["applied"]
    require(leader == node and "retry" not in batch and detail[4:] == ["False", "False"],
            "Unexpected leader, retry or sequence conflict")
    return applied, int(detail[2]), int(detail[3])


def path_for(events, key, request, callbacks, short_gateway=None):
    http, intent, headers = request
    item = events[key]
    reserved, _, leader, (pop_batch, pop_op, attempt) = item["reserved"]
    pop = events[pop_batch]
    pop_end, pop_index, pop_term = check_batch(pop, leader)
    if "member" not in item:
        require(short_gateway is not None and headers >= short_gateway,
                f"Unexplained missing push: {key}")
        committed, index, term = None, None, pop_term
    else:
        committed, index, term = check_batch(events[item["member"][3][0]], leader)
        require(intent <= committed <= headers and committed <= reserved and index <= pop_index,
                f"Bad push: {key}")
    op = events[pop_op]
    submitted, _, _, (requested,) = op["submitted"]
    require(op["pop"][3] == [pop_batch] and pop_end == reserved
            and term == pop_term and attempt == "0",
            f"Bad push or reservation: {key}")
    validated = pop["validated"][0]
    transport = item["transport"][0]
    done, _, worker, (status, observed, generation) = item["done"]
    require(worker == leader and observed == attempt and status == "204"
            and intent <= reserved and submitted <= reserved <= validated <= transport <= done,
            f"Bad dispatch: {key}")
    row = dict(http=http, intent=intent, committed=committed, reserved=reserved,
               pop_op=pop_op, requested=int(requested), submitted=submitted,
               validated=validated, same=pop_index == index,
               reserve=None if committed is None else (reserved - committed) / MS, dispatch=(transport - reserved) / MS,
               transport=(done - transport) / MS, to_send=(transport - intent) / MS,
               pop_wait=(op["pop"][0] - submitted) / MS, pop_ms=(validated - submitted) / MS)
    if callbacks:
        collected, _, _, (ordinal, remaining) = item["collected"]
        published, _, _, (op_id,) = item["response"]
        ack = events[op_id]
        batch_start, _, _, (batch_id,) = ack["admission"]
        batch = events[batch_id]
        end, ack_index, ack_term = check_batch(batch, leader)
        confirmed, _, _, result = ack["settled"]
        accepted = batch["validated"][0]
        released, _, owner, tracking = item["released"]
        require(0 <= int(ordinal) < int(remaining) and result == [batch_id, "True", key]
                and owner == leader and confirmed == end
                and tracking == [attempt, generation] and term == ack_term and pop_index < ack_index
                and done <= collected <= published <= batch_start <= end <= accepted <= released,
                f"Unverified worker response: {key}")
        row.update(ack_batch=batch_id, done=done, collected=collected, settled=end,
                   accepted=accepted, released=released,
                   ordinal=int(ordinal), remaining=int(remaining), collect=(collected - done) / MS,
                   build=(published - collected) / MS, batch_wait=(batch_start - published) / MS,
                   replicate=(end - batch_start) / MS, confirm=(accepted - end) / MS,
                   remove=(released - accepted) / MS, held=(released - reserved) / MS,
                   done_to_release=(released - done) / MS, durable=(end - reserved) / MS)
    return row


def prefixes(rows):
    """Reconstruct the initial queue prefix of each single-reader drain."""
    ordered = sorted(rows, key=lambda row: (row["collected"], row["ordinal"]))
    head, tail, elapsed = [], [], []
    start = splits = drains = 0
    while start < len(ordered):
        size = ordered[start]["remaining"]
        batch = ordered[start:start + size]
        require(0 < size <= 256 and len(batch) == size, "Incomplete drain")
        begin = batch[0]["collected"]
        require(all(row["done"] <= begin for row in batch), "Completion after drain start")
        split = size > 128 and batch[128]["ordinal"] == 0
        splits += split
        groups = [batch[:128], batch[128:]] if split else [batch]
        remaining = size
        for group in groups:
            require(all(row["remaining"] == remaining and row["ordinal"] == i
                        for i, row in enumerate(group)), "Unexpected drain order")
            require(max(row["accepted"] for row in group) <= min(row["released"] for row in group),
                    "Group released before final confirmation")
            remaining -= len(group)
        if split:
            require(max(row["released"] for row in groups[0]) <= groups[1][0]["collected"],
                    "Overlapping confirmation groups")
        if size > 128:
            head.extend(batch[:128])
            tail.extend(batch[128:])
            elapsed.append((max(row["released"] for row in batch) - begin) / MS)
        start += size
        drains += 1
    require(splits in (0, len(elapsed)), "Mixed group limits")
    return dict(drains=drains, large_drains=len(elapsed), splits=splits, tail_count=len(tail),
                large_drain_mean=mean(elapsed) if elapsed else None,
                **{f"{part}_{field}": mean(row[field] for row in items) if items else None
                   for part, items in (("head", head), ("tail", tail))
                   for field in ("collect", "done_to_release")})


def pressure(rows, limit):
    # Integrate pending IDs over time, including the final reservations.
    # Union of overlapping response publications, never one charge per callback.
    changes = defaultdict(Counter)
    pops = set()
    for row in rows:
        for name, a, b in (("pending", "committed", "reserved"), ("busy", "reserved", "settled"),
                           ("response", "collected", "released")):
            if name == "pending" and row[a] is None:
                continue
            changes[row[a]][name] += 1
            changes[row[b]][name] -= 1
        if row["pop_op"] not in pops:
            pops.add(row["pop_op"])
            changes[row["submitted"]]["pop"] += 1
            changes[row["validated"]]["pop"] -= 1
    current, area = Counter(), Counter()
    start = previous = min(changes)
    peak = 0
    for t, change in sorted(changes.items()):
        span = t - previous
        weight = span * current["pending"]
        area["pending"] += weight
        area["busy"] += current["busy"] * span
        if current["busy"] == limit:
            area["full"] += weight
            area["full_time"] += span
        if current["response"]:
            area["response"] += weight
        if current["pop"]:
            area["pop"] += weight
        current.update(change)
        require(min(current.values()) >= 0 and current["busy"] <= limit and current["pop"] <= 1,
                f"Inconsistent occupancy at {t}")
        peak = max(peak, current["busy"])
        previous = t
    require(not any(current.values()), "Unbalanced occupancy")
    span = max(previous - start, 1)
    return dict(peak_running=peak, mean_running=area["busy"] / span,
                full_time_pct=100 * area["full_time"] / span,
                **{f"pending_{k}_pct": 100 * area[k] / max(1, area["pending"])
                   for k in ("full", "response", "pop")})


def analyze(folder, nodes, callbacks):
    ids, views = {}, []
    p99, requests = measurements(folder, 256, ids)
    start = min(t for _, t, _ in requests.values())
    end = max(t for _, _, t in requests.values())
    coverage = {}
    events, _, _ = read_nodes(nodes, end, slots=views, coverage=coverage)
    short = [node for node, last in coverage.items() if last < end]
    leaders = {events[k]["reserved"][2] for k in requests}
    require(len(leaders) == 1 and not leaders.intersection(short), "Incomplete leader observations")
    cutoff = min((coverage[n] for n in short), default=None)
    rows = [path_for(events, k, v, callbacks, cutoff) for k, v in requests.items()]
    linked = [r for r in rows if r["committed"] is not None]
    last_pop = max(r["reserved"] for r in rows)
    views = [v for v in views if start <= v[0] <= last_pop]
    require(len({v[1] for v in views}) == 1 and {v[2] for v in views} == {256}, "Worker or limit changed")
    for _, _, limit, _, running, active, free in views:
        require(free == limit - max(active, running) and free >= 0, "Invalid free slot count")
    demand = [v for v in views if v[3] > 0]
    batches = Counter(r["pop_op"] for r in rows)
    pop_times = sorted({r["reserved"] for r in rows})
    intervals = [(b - a) / MS for a, b in zip(pop_times, pop_times[1:])]
    require(all(batches[r["pop_op"]] <= r["requested"] for r in rows), "Pop exceeded requested count")
    summary = dict(**schedule(folder, requests, ids), **backlog(linked), http_p99=p99,
                   short_gateways=len(short), unlinked=len(rows) - len(linked),
                   missing_accepted=sum("accepted" not in events[k] for k in requests),
                   worker_paths=len(rows),
                   views=len(views), demand_views=len(demand), full_views=sum(v[-1] == 0 for v in demand),
                   pops=len(batches), mean_pop=mean(batches.values()), max_pop=max(batches.values()),
                   interval_mean=mean(intervals), interval_p99=percentile(intervals, .99))
    stages = ["pop_wait", "pop_ms", "transport", "to_send"]
    if callbacks:
        summary.update(**pressure(rows, 256), **prefixes(rows),
                       ack_batches=len({r["ack_batch"] for r in rows}),
                       groups=sum(r["ordinal"] == 0 for r in rows),
                       reached_128=sum(r["ordinal"] == 127 for r in rows),
                       beyond_128=sum(r["ordinal"] >= 128 for r in rows),
                       max_group=max(r["ordinal"] for r in rows) + 1,
                       max_prefix=max(r["remaining"] for r in rows))
        stages.extend(["collect", "build", "batch_wait", "replicate", "confirm",
                       "remove", "held", "done_to_release", "durable"])
    for stage in stages:
        times = [r[stage] for r in rows]
        summary[stage + "_mean"] = mean(times)
        summary[stage + "_p99"] = percentile(times, .99)
    if len(linked) != len(rows):
        # No point estimates for pending time or depth when a push timestamp is missing.
        for key in summary:
            if key.startswith(("reserve_", "pending_", "dispatch_")) or key in (
                    "same_entry", "peak_pending", "mean_pending", "window_ms"):
                summary[key] = None
    return summary


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("campaign", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--probes", type=Path, help="Omit for a schedule-only check")
    parser.add_argument("--partial", action="store_true", help="First overlay without WorkerResponse")
    args = parser.parse_args()
    paths = sorted(args.campaign.glob("http-attempt-*/[1-4]-*/workload"))
    require(paths and (args.probes or not args.partial), "No roles or missing partial traces")
    if args.probes:
        files = sorted(args.probes.glob("node-*.csv"), key=lambda f: int(f.stem.split("-")[-1]))
        require(len(files) == len(paths) * 3, "Missing node traces")
    output = []
    for i, folder in enumerate(paths):
        if args.probes:
            row = analyze(folder, files[3 * i:3 * i + 3], not args.partial)
        else:
            ids = {}
            _, requests = measurements(folder, 256, ids)
            row = schedule(folder, requests, ids)
        print(folder.parent.name, row["dispatched_s"], row["late_p99"], flush=True)
        output.append(dict(block=folder.parents[1].name[-1], role=folder.parent.name, **row))
    require(len({r["target_s"] for r in output}) == 1, "Mixed rates")
    write(args.output, output)


if __name__ == "__main__":
    main()
