"""Reconcile local diagnostic submissions with target bytes and independent worker traces."""
import collections
import gzip
from datetime import datetime, timezone
import time
import csv
import json
import math
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "platform"))
from review import save, attribution, metrics

SEC = 10000000
EPOCH = 62135596800 * SEC
MIB = 1048576


def tails(name, values):
    data = sorted(values)
    if not data:
        return {}
    return {f"{name}_p{n}_ms": data[math.ceil(n*len(data)/100)-1] / 10000 for n in (50, 95, 99)}


def rows(path):
    with path.open() as stream:
        for record in csv.reader(stream):
            if record:
                yield record


def classify(s, direct):
    if (s[7] == "202" and s[8] and not direct) or (s[7] == "204" and direct):
        return "accepted"
    if s[7] == "429" and not s[8] and float(s[9] or 0) > 0:
        return "refused"
    return "uncertain"


def reconcile(submissions, receipts, direct=False, verify=True):
    counts = collections.Counter()
    good = []
    for s in submissions:
        verdict = classify(s, direct)
        counts[verdict] += 1
        found = receipts.get(s[0], [])
        if verdict != "accepted":
            counts[verdict + "_received"] += len(found)
            continue
        if not found:
            counts["missing"] += 1
            continue
        counts["duplicate"] += len(found) - 1
        for r in found:
            if s[8] != r[1]:
                counts["wrong_id"] += 1
            elif r[5] != s[10] or (verify and r[6] != s[11]):
                counts["corrupt"] += 1
            elif r is found[0]:
                good.append((s, r))
    return counts, good


def stage(root, part, spec, start, end, samples, host, probes):
    directory = root / "workload"
    sent = list(rows(directory / f"load-{part:02}.sent"))
    seen = collections.defaultdict(list)
    for r in rows(directory / f"load-{part:02}.seen"):
        seen[r[0]].append(r)
    fields = spec.split("/")
    _, hz, seconds, workers = map(int, fields[:4])
    last, drained, finish = end
    stop = start + seconds * SEC
    direct = "direct" in fields
    assert {s[0] for s in sent} == set(map(str, range(hz * seconds))) and len(sent) == hz * seconds
    assert set(seen).issubset({s[0] for s in sent})
    accepted_ids = [s[8] for s in sent if s[7] == "202" and s[8]]
    assert len(accepted_ids) == len(set(accepted_ids))
    tag = dict(run=root.name, stage=part, spec=spec)
    observed = [r for r in probes if start <= r[0] <= finish]
    confirmed = {r[4][1]: r[0] for r in observed if r[1] == "confirmed"}
    started = time.monotonic()
    groups = []
    for size, name in sorted({(int(s[10]), s[1]) for s in sent}):
        group = [s for s in sent if int(s[10]) == size and s[1] == name]
        stats, delivered = reconcile(group, seen, direct, "plain" not in fields)
        groups.append((size, name, group, stats, delivered))
    check_s = time.monotonic() - started
    for size, name, group, stats, delivered in groups:
        pending = [s for s in group if classify(s, direct) == "accepted"]
        checked = [(s, r) for s, r in delivered if s[8] in confirmed]
        ack = [confirmed[s[8]] - int(s[4]) for s, r in checked]
        elapsed = (finish-start)/SEC + check_s
        rates = dict(target_s=len(group)/seconds, issued_s=sum(int(s[4]) < stop for s in group)/seconds,
                     accepted_s=sum(int(s[5]) < stop for s in pending)/seconds,
                     arrived_s=sum(int(r[2]) < stop for s, r in delivered)/seconds,
                     read_s=sum(int(r[4]) < stop for s, r in delivered)/seconds,
                     confirmed_s=sum(confirmed[s[8]] < stop for s, r in checked)/seconds if probes and not direct else None,
                     verified_s=len(delivered)/elapsed, useful_MiB_s=len(delivered)*size/MIB/elapsed)
        yield "intake", dict(**tag, size=size, function=name, sent=len(group), **{k: stats[k] for k in (
            "accepted", "refused", "uncertain", "refused_received", "uncertain_received", "missing", "duplicate",
            "wrong_id", "corrupt")}, status503=sum(s[7] == "503" for s in group),
            read=len(delivered), sha_verified=0 if "plain" in fields else len(delivered), confirmed=len(checked) if probes and not direct else None,
            body_error=sum(bool(s[12]) for s in group), **rates, late_slots=sum(int(s[6])*hz >= SEC for s in group),
            **tails("lag", [max(0, int(s[6])) for s in group]),
            **tails("http", [int(s[5])-int(s[4]) for s in pending]),
            **tails("arrival", [int(r[2])-int(s[4]) for s, r in delivered]),
            **tails("start", [int(r[3])-int(s[4]) for s, r in delivered]),
            **tails("read", [int(r[4])-int(s[4]) for s, r in delivered]),
            **tails("hash", [int(r[7]) for s, r in delivered]), **tails("ack", ack),
            drain_s=(drained-last)/SEC if drained else None, verified_total_s=elapsed, offline_join_s=check_s,
            after_resume=sum(int(s[4]) >= start+12*SEC for s in pending) if "pause" in fields else None)
    if direct:
        return
    # Lower bound for completed original puts only. The existing transfer
    # budget also covers peer pulls. An unmatched tail is never invented.
    windows, active = [], {}
    for when, kind, _, _, details in sorted(observed):
        if kind == "transfer":
            active[details[1]] = (when, int(details[0]))
        if kind == "announce" and details[1] in active:
            acquired, size = active.pop(details[1])
            windows.extend(((acquired, size), (when, -size)))
    peak = live = 0
    for _, size in sorted(windows):
        live += size
        peak = max(peak, live)
    snapshots = [r for r in observed if r[1] == "stock"]
    def stock(a, b):
        subset = [r for r in snapshots if a <= r[0] < b]
        latest = [s for s in host if a <= s["ticks"] < b and "files" in s]
        return dict(queue=max((int(r[3]) for r in subset), default=None),
                    bytes=max((int(r[4][0]) for r in subset), default=None),
                    in_flight=max((int(r[4][2]) for r in subset), default=None),
                    oldest_s=max(((r[0] - int(r[4][1])) / SEC for r in subset if int(r[4][1])), default=0),
                    files=max((sum(f[0] for f in s["files"]) for s in latest), default=None),
                    files_MiB=max((sum(f[1] for f in s["files"])/MIB for s in latest), default=None),
                    max_node_MiB=max((max(f[1] for f in s["files"])/MIB for s in latest), default=None),
                    allocated_MiB=max((sum(f[2] for f in s["files"])/MIB for s in latest), default=None),
                    free_GiB=min((s["host"]/1024**3 for s in latest), default=None))
    span = {k + "AtUtc": datetime.fromtimestamp((v-EPOCH)/SEC, timezone.utc).isoformat()
            for k, v in (("Started", start), ("Finished", finish))}
    yield "stock", dict(**tag, **stock(start, finish), peak_put_reservations_MiB=peak/MIB if windows else None,
                        **attribution(span, samples, len(accepted_ids)))
    if "pause" in fields:
        for i in range(math.ceil((finish-start)/SEC)):
            a, b = start + i*SEC, start + (i+1)*SEC
            yield "timeline", dict(**tag, second=i, **stock(a, b),
                issued=sum(a <= int(s[4]) < b for s in sent),
                accepted=sum(a <= int(s[5]) < b and s[7] == "202" for s in sent),
                refused=sum(a <= int(s[5]) < b and s[7] == "429" for s in sent),
                arrived=sum(a <= int(r[2]) < b for batch in seen.values() for r in batch),
                read=sum(a <= int(r[4]) < b for batch in seen.values() for r in batch),
                confirmed=sum(a <= t < b for t in confirmed.values()) if probes else None)
    for kind in ("transfer", "save", "hash", "write", "fsync", "announce", "copies", "metadata", "admitted", "pull",
                 "cleanup", "replicate", "barrier", "snapshot", "sync", "publish"):
        events = [r for r in observed if r[1] == kind]
        if events:
            durations = [r[2] for r in events]
            yield "costs", dict(**tag, event=kind, count=len(events), summed_ms=sum(durations)/10000,
                                max_ms=max(durations)/10000, **tails("duration", durations))


def extract(root):
    directory = root / "workload"
    if not json.loads((directory / "status.json").read_text())["passed"]:
        raise ValueError(f"Incomplete run {root}")
    samples = list(metrics(directory))
    with gzip.open(directory / "metrics.jsonl.gz", "rt") as source:
        series = []
        for line in source:
            sample = json.loads(line)
            nodes = []
            for node in sample["nodes"]:
                data = {}
                for entry in node.get("raw", "").splitlines():
                    if entry.startswith(("slimfaas_async_admission_", "slimdata_state_queue_items ")):
                        metric, value, *_ = entry.split()
                        data[metric.removeprefix("slimfaas_async_admission_")] = float(value)
                if data:
                    nodes.append(data)
            if len(nodes) == 3:
                series.append((EPOCH + int(datetime.fromisoformat(sample["utc"]).timestamp()*SEC), nodes))
    probes = []
    for file in root.glob("node-*.csv"):
        with file.open() as stream:
            for line in stream:
                row = line.rstrip().split(",")
                if line.endswith("\n") and len(row) >= 6:
                    probes.append((int(row[1]), row[0], int(row[2]), row[3], row[4:]))
    with (root.parent / ("watch-" + root.name) / "host.jsonl").open() as stream:
        host = [json.loads(line) for line in stream]
    for s in host:
        s["ticks"] = EPOCH + int(s["time"] * SEC)
    plans = {}
    for r in rows(directory / "workload.log"):
        if r[0] == "Intake":
            plans[r[1]] = (r[2], int(r[4]))
        if r[0] == "Finish":
            spec, start = plans.pop(r[1])
            end = list(map(int, r[2:]))
            yield from stage(root, int(r[1]), spec, start, end, samples, host, probes)
            data = [n for t, nodes in series if start <= t <= end[-1] for n in nodes]
            if not data:
                continue
            def peak(name):
                return max((n[name] for n in data if name in n), default=None)
            yield "budgets", dict(run=root.name, stage=r[1], spec=spec,
                sampled_items=peak("slimdata_state_queue_items"),
                peak_excess_messages_since_start=peak('peak_excess{budget="messages"}'),
                retained=peak('file_bytes{state="retained"}'), reserved=peak('file_bytes{state="reserved"}'),
                paused_files=peak('paused{budget="files"}'), paused_queue=peak('paused{budget="queue"}'),
                resumes_files_per_node_max_since_start=peak('resumed_total{budget="files"}'),
                raft_age_s=peak('view_age_seconds{view="raft"}'), disk_age_s=peak('view_age_seconds{view="storage"}'))
    if plans:
        raise ValueError(f"Unfinished stages {plans}")


if __name__ == "__main__":
    output = collections.defaultdict(list)
    for path in sys.argv[2:]:
        for label, record in extract(Path(path)):
            output[label].append(record)
    for label, result in output.items():
        save(Path(sys.argv[1]) / (label + ".csv"), result)
