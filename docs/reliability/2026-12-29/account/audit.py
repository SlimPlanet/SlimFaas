"""Audit isolated idle windows and join macOS process and WAL observations."""
import argparse
from collections import Counter, defaultdict
import csv
from datetime import datetime
import hashlib
import json
from pathlib import Path
import runpy
from statistics import median


def require(ok, message):
    if not ok:
        raise ValueError(message)


def seconds(value):
    return datetime.fromisoformat(value).timestamp()


def windows(folder, controlled):
    result = json.loads((folder / "results.json").read_text())
    paced, = [r for r in result["AsyncWorkloads"] if r["LoadShape"] == "paced"]
    starts = {n["Node"]: n["ProcessStartTimeSeconds"] for n in paced["Resources"]["InitialSnapshot"]["Nodes"]}
    require(len(starts) == 3, "Missing node")
    bounds = {}
    idle = defaultdict(dict)
    for line in (folder / "workload.log").read_text().splitlines():
        if line.startswith("IdleWindow,"):
            _, label, node, started, t0, t1, *values = line.split(",")
            require(node not in idle[label] and starts.get(node) == float(started), "Node changed or repeated")
            cpu0, cpu1, raft0, raft1, diag0, diag1, rss = map(float, values)
            require(cpu1 >= cpu0 and raft1 >= raft0 and diag1 > diag0 and rss > 0, "Invalid idle counters")
            idle[label][node] = (seconds(t0), seconds(t1), cpu1 - cpu0, raft1 - raft0, rss)
    require(set(idle) == ({"before", "after"} if controlled else set()), "Incomplete idle controls")
    for label, per_node in idle.items():
        require(per_node.keys() == starts.keys(), "Incomplete idle node set")
        start, end, cpu, raft, peak = zip(*per_node.values())
        require(min(end) - max(start) >= 24 and len(set(peak)) == 1, "Invalid idle duration or RSS")
        bounds[label] = (min(start), max(end), sum(cpu), sum(raft), peak[0], 0)
    for run in result["LatencyRuns"] + result["AsyncWorkloads"]:
        mode = run.get("Mode", run["LoadShape"])
        if mode not in ("async", "paced", "burst"):
            continue
        r = run.get("AsyncResources") or run["Resources"]
        n = run.get("Completed", run.get("Accepted"))
        require(n > 0 and not run["Failed"] and mode not in bounds, "Invalid workload")
        require(n == (run.get("AsyncDelivery") or run["Delivery"])["UniqueCount"], "Delivery gap")
        bounds[mode] = (seconds(r["StartedAtUtc"]), seconds(r["FinishedAtUtc"]),
                        r["CpuSeconds"], r["RaftEntries"], r["PeakWorkingSetBytes"], n)
    previous = 0
    order = ("async", "before", "paced", "after", "burst") if controlled else ("async", "paced", "burst")
    for label in order:
        start, end, *values = bounds[label]
        require(previous < start < end, "Overlapping windows")
        previous = end
        yield label, start, end, *values


def nearest(host, t):
    return min(host, key=lambda row: abs(row["observed"] - t))


def process_delta(a, b, hardware=False):
    pids = {p for p, item in a["procs"].items() if item[0] == "node"}
    require(len(pids) == 3 and pids == {p for p, item in b["procs"].items() if item[0] == "node"},
            "Node identity changed")
    result = Counter()
    keys = ("user_s", "kernel_s", "pageins", "wakeups", "read", "written")
    if hardware:
        keys += ("instructions", "cycles", "logical_write")
    for pid in pids:
        old, new = a["rusage"][pid], b["rusage"][pid]
        require(old and new and old["start"] == new["start"] > 0, "Process restart or missing rusage")
        for key in keys:
            require(key in old and key in new, "Counter unavailable")
            require(new[key] >= old[key], "Process counter reset")
            result[key] += new[key] - old[key]
    return result


def os_data(host, start, end, hardware=False):
    a, b = nearest(host, start), nearest(host, end)
    elapsed = b["observed"] - a["observed"]
    error = max(abs(start - a["observed"]), abs(end - b["observed"]))
    require(elapsed > 0 and error < 1.5, "Unmatched sampler endpoints")
    d = process_delta(a, b, hardware)
    extra = {}
    if hardware:
        cpu = d["user_s"] + d["kernel_s"]
        require(cpu > 0 and d["instructions"] > 0 and d["cycles"] > 0, "Empty hardware interval")
        extra = dict(instructions=d["instructions"], cycles=d["cycles"], logical_write=d["logical_write"],
                     instructions_billion_s=d["instructions"] / elapsed / 1e9,
                     cycles_per_instruction=d["cycles"] / d["instructions"],
                     billion_cycles_per_cpu_s=d["cycles"] / cpu / 1e9)
    return dict(observed_s=elapsed, max_skew_s=error,
                os_user_cores=d["user_s"] / elapsed, os_kernel_cores=d["kernel_s"] / elapsed,
                node_write_mib_s=d["written"] / elapsed / 2**20, node_read_mib_s=d["read"] / elapsed / 2**20,
                node_pageins_s=d["pageins"] / elapsed, node_interrupt_wakeups_s=d["wakeups"] / elapsed,
                disk_write_mib_s=(b["disk"]["Bytes (Write)"] - a["disk"]["Bytes (Write)"]) / elapsed / 2**20,
                **extra)


def read_probe(path):
    events = []
    entries = {}
    partial = 0
    with path.open() as stream:
        for line in stream:
            if not line.endswith("\n"):
                partial += 1
                continue
            kind, ticks, duration, index, size, *args = line.rstrip("\n").split(",")
            stamp = (int(ticks) - 621355968000000000) / 10**7
            event = (stamp, kind, int(duration) / 10000, int(index), int(size), args)
            events.append(event)
            if kind == "apply":
                require(int(index) not in entries, "Repeated index on the same node")
                entries[int(index)] = event
    return events, entries, partial


def agree(replicas, index):
    require(len(replicas) == 3 and all(index in r for r in replicas), f"Missing replica for {index}")
    def identity(event):
        term, command, _, *details = event[5]
        return event[4], term, command, details
    require(all(identity(r[index]) == identity(replicas[0][index]) for r in replicas[1:]),
            f"Replica disagreement at {index}")
    require(sum(int(r[index][5][2]) for r in replicas) == 1, "Missing or ambiguous local apply context")


def entry_counts(replicas, start, end):
    totals = Counter()
    groups = Counter()
    membership = Counter()
    sizes = Counter()
    indices = set()
    observed = set()
    for node in replicas:
        for index, event in node.items():
            stamp, _, _, _, size, args = event
            if not start <= stamp < end:
                continue
            require(args[1] == "20", "Unclassified Raft command")
            observed.add(index)
            if args[2] != "1":
                continue
            agree(replicas, index)
            require(index not in indices, "Duplicate entry")
            indices.add(index)
            requests, duplicates, gaps, items, rejected = map(int, args[3:8])
            require(not (duplicates or gaps), "Duplicate or discontinuous producer")
            op = Counter()
            for field in args[8].rstrip("|").split("|"):
                name, value = field.split(":")
                op[name] += int(value)
            require(op["k12"] == sum(v for k, v in op.items() if k.startswith("a")), "Admission gap")
            operations = sum(v for k, v in op.items() if k.startswith("k"))
            labels = []
            for name, count in (("push", op["k5"]), ("reserve", op["k6"] + op["a3"] + op["a10"]),
                                ("response", op["k7"] + op["a9"])):
                if count:
                    labels.append(name)
                    totals[name] += count
            other = operations - op["k5"] - op["k6"] - op["a3"] - op["a10"] - op["k7"] - op["a9"]
            if other:
                labels.append("other")
            group = "+".join(labels)
            groups[group] += 1
            sizes[group] += size
            membership.update(op)
            totals.update(dict(entries=1, payload=size, requests=requests, operations=operations,
                               reserved_items=items, rejected=rejected, other=other))
    for index in observed - indices:
        # A follower can finish inside the interval after the leader finished
        # outside it. Check those copies too, but count by leader time only.
        agree(replicas, index)
    if indices:
        require(max(indices) - min(indices) + 1 == len(indices), "Nonconsecutive Raft indices")
        totals.update(first_index=min(indices), last_index=max(indices))
    return totals, groups, sizes, membership


def intervals(probes, start, end):
    count, duration, size = Counter(), Counter(), Counter()
    for events, _, _ in probes:
        for stamp, kind, ms, _, length, _ in events:
            if start <= stamp < end:
                count[kind] += 1
                duration[kind] += ms
                size[kind] += length
    return dict(appends=count["append"] + count["at"] + count["range"],
                append_ms=duration["append"] + duration["at"] + duration["range"],
                flushes=count["flush"], flush_ms=duration["flush"], commits=count["commit"],
                commit_ms=duration["commit"], applied=count["apply"], apply_ms=duration["apply"],
                snapshots=count["sync"], snapshot_bytes=size["sync"], snapshot_ms=duration["snapshot"],
                snapshot_sync_ms=duration["sync"], snapshot_barrier_ms=duration["barrier"])


def paced_intervals(folder, host, probes, hardware):
    result = json.loads((folder / "results.json").read_text())
    run, = [r for r in result["AsyncWorkloads"] if r["LoadShape"] == "paced"]
    steady, = [r for r in result["LatencyRuns"] if r["Mode"] == "async"]
    samples = run["Resources"]["Samples"]
    reader = Path(__file__).resolve().parents[2] / "2026-12-28/final/replay/windows.py"
    metrics = runpy.run_path(str(reader))["counters"](folder)
    preceding = seconds(steady["AsyncResources"]["FinishedAtUtc"])

    def stamp(sample):
        return median(seconds(n["CapturedAtUtc"]) for n in sample["Nodes"])

    def nearest_sample(offset):
        return min(range(len(samples)), key=lambda i: abs(stamp(samples[i]) - stamp(samples[0]) - offset))

    stop = nearest_sample(6)
    require(abs(stamp(samples[stop]) - stamp(samples[0]) - 6) < 0.6, "Early CPU boundary missing")
    boundaries = [("early", 0, stop)]
    if run["Accepted"] == 600:
        middle = nearest_sample(12)
        boundaries.extend([("next", stop, middle), ("rest", middle, -1)])
    for period, i, j in boundaries:
        a, b = samples[i], samples[j]
        elapsed = stamp(b) - stamp(a)
        require(elapsed > 0 and b["CpuSeconds"] >= a["CpuSeconds"], "Invalid CPU interval")
        t0, first = min(metrics, key=lambda x: abs(x[0] - stamp(a)))
        t1, last = min(metrics, key=lambda x: abs(x[0] - stamp(b)))
        require(t1 > t0 and max(abs(t0 - stamp(a)), abs(t1 - stamp(b))) < 1.6, "Missing metric sample")
        def delta(name):
            return sum(y[name] - x[name] for x, y in zip(first, last))

        costs = intervals(probes, stamp(a), stamp(b)) if probes else {}
        node_cpu = [(y["CpuSeconds"] - x["CpuSeconds"]) / elapsed
                    for x, y in zip(a["Nodes"], b["Nodes"])]
        yield dict(period=period, since_steady_s=stamp(a) - preceding,
                   start_s=stamp(a) - stamp(samples[0]), elapsed_s=elapsed,
                   cpu_cores=(b["CpuSeconds"] - a["CpuSeconds"]) / elapsed,
                   rss_start_mib=a["WorkingSetBytes"] / 2**20, rss_end_mib=b["WorkingSetBytes"] / 2**20,
                   node0_cores=node_cpu[0], node1_cores=node_cpu[1], node2_cores=node_cpu[2],
                   metric_s=t1 - t0, allocated_mib_s=delta("gc_heap_total_allocated") / (t1 - t0) / 2**20,
                   gc_pause_ms=delta("gc_pause_time") * 1000, contentions=delta("monitor_lock_contentions"),
                   pool_start=sum(x["thread_pool_thread_count"] for x in first),
                   pool_end=sum(x["thread_pool_thread_count"] for x in last),
                   **os_data(host, stamp(a), stamp(b), hardware), **costs)


def audit(campaign, output):
    host = [json.loads(line) for line in (campaign.parent / (campaign.name + "-host.jsonl")).read_text().splitlines()]
    host = [h for h in host if "observed" in h]
    roles = sorted(campaign.glob("http-attempt-*/[1-4]-*/workload"))
    probe_dir = campaign.parent / (campaign.name + "-probes")
    files = sorted(probe_dir.glob("node-*.csv"), key=lambda f: int(f.stem.split("-")[-1]))
    require(len(roles) in (4, 8) and (not probe_dir.exists() or len(files) == 3 * len(roles)), "Incomplete block")
    tables = defaultdict(list)
    for i, folder in enumerate(roles):
        identity = dict(campaign=campaign.name, block=folder.parent.parent.name.rsplit("-", 1)[-1],
                        role=folder.parent.name)
        paths = files[3 * i:3 * i + 3]
        probes = [read_probe(path) for path in paths]
        for path, (events, entries, partial) in zip(paths, probes):
            tables["nodes"].append(dict(**identity, file=path.name, rows=len(events), entries=len(entries),
                                        partial=partial, sha256=hashlib.sha256(path.read_bytes()).hexdigest()))
        hardware = campaign.name == "cycles"
        for segment in paced_intervals(folder, host, probes, hardware):
            tables["segments"].append(dict(**identity, **segment))
        rows = {}
        controlled = campaign.name not in ("continuous", "short", "countedShort", "cycles")
        for mode, start, end, cpu, raft, peak, n in windows(folder, controlled):
            key = dict(**identity, mode=mode)
            row = dict(**key, start_utc_s=start, end_utc_s=end, duration_s=end - start, accepted=n,
                       cpu_s=cpu, cores=cpu / (end - start), peak_mib=peak / 2**20, counter_delta=raft)
            if mode != "burst":
                row.update(os_data(host, start, end, hardware))
            tables["usage"].append(row)
            rows[mode] = row
            if not probes:
                continue
            pids = set(nearest(host, start)["procs"])
            require(all(p.name.split("-")[1] in pids for p in paths), "Probe file belongs to a different process")
            ts, groups, sizes, counts = entry_counts([p[1] for p in probes], start, end)
            require(all(min(event[0] for event in events) < start and max(event[0] for event in events) > end
                        for events, _, _ in probes), "Truncated observation interval")
            require(ts["push"] == ts["reserved_items"] == ts["response"] == n,
                    "Unmatched push, reservation or confirmation")
            tables["ledger"].append(dict(**key, **{k: ts[k] for k in (
                "first_index", "last_index", "entries", "payload", "requests", "operations", "push", "reserve", "reserved_items", "response",
                "other", "rejected")}, **intervals(probes, start, end)))
            for group, number in groups.items():
                tables["groups"].append(dict(**key, group=group, entries=number, payload_bytes=sizes[group]))
            for name, number in counts.items():
                tables["commands"].append(dict(**key, field=name, operations=number))
        if not controlled:
            continue
        rate = median(rows[period]["cores"] for period in ("before", "after"))
        paced = rows["paced"]
        paced["background_estimate_ms_op"] = 1000 * rate * paced["duration_s"] / paced["accepted"]
        paced["increment_estimate_ms_op"] = 1000 * paced["cpu_s"] / paced["accepted"] - paced["background_estimate_ms_op"]

    output.mkdir(exist_ok=True, parents=True)
    for name, data in tables.items():
        with (output / (name + ".csv")).open("w") as stream:
            writer = csv.DictWriter(stream, fieldnames=list(max(data, key=len)), lineterminator="\n")
            writer.writeheader()
            for row in data:
                writer.writerow({k: round(v, 7) if isinstance(v, float) else v for k, v in row.items()})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("campaign", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    audit(args.campaign, args.output)
