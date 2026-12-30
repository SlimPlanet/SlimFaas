"""Reconcile outgoing IP flow bins with server requests and three replicated ledgers."""
from collections import Counter, defaultdict
from datetime import datetime
import csv
import json
from pathlib import Path
import math
import statistics
import sys
from review import save
from rates import quantile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "2026-12-29/ready"))
from join import Producer, entry_counts, read_probe, require

EPOCH = 621355968000000000
RAFT = {"appendRpc", "heartbeat", "election", "snapshotRpc", "otherRaft"}
NET = ("payload", "ipv4", "frames", "packets", "syn", "fin", "reset")


def intervals(root):
    folder = root / "workload"
    stages = {}
    for line in (folder / "workload.log").read_text().splitlines():
        if line.startswith(("Stage,", "End,")):
            action, number, name, ticks = line.split(",")
            stage = int(number)
            timestamp = (int(ticks) - EPOCH) / 1e7
            if action == "Stage":
                stages[stage] = timestamp
            elif name.startswith("idle"):
                yield stage, name, stages[stage], timestamp, 0, 0, {}
            else:
                r = json.loads((folder / f"part-{stage:02}.json").read_text())
                res = r.get("AsyncResources") or r["Resources"]
                a, b = [datetime.fromisoformat(res[k + "AtUtc"]).timestamp() for k in ("Started", "Finished")]
                yield stage, name, a, b, r.get("Completed", r.get("Accepted")), (
                    r.get("AsyncDelivery") or r["Delivery"])["UniqueCount"], res


def distribution(prefix, values):
    return {f"{prefix}_P{p}": quantile(values, p / 100) for p in (50, 95, 99)}


def grouping(probes, a, b):
    totals, groups, sizes, membership = entry_counts([p[1] for p in probes], a, b)
    counts, latencies = Counter(), defaultdict(list)
    batches = {}
    for events, _, _ in probes:
        producer = Producer(events)
        for key, batch in producer.by_id.items():
            batches[key] = (producer, batch)
    for events, _, _ in probes:
        for t, tag, duration, index, size, fields in events:
            if not a <= t < b:
                continue
            if tag in ("replicate", "flush", "snapshot", "sync", "apply"):
                latencies[tag + "_ms"].append(duration)
                if tag == "replicate":
                    latencies["wait_ms"].append(float(fields[1]))
            if tag == "select":
                counts["leader_left"] += int(fields[4])
            if tag != "apply" or fields[2] != "1":
                continue
            latencies["bytes"].append(size)
            ids = fields[9].split("|")
            latencies["producers"].append(len(ids))
            for key in ids:
                p, batch = batches[key]
                require(batch.ack and batch.sequence > 0, "missing producer ACK")
                counts["retries"] += batch.retries
                counts["producer_left"] += batch.left
                counts["capacity"] += int(len(batch.items) == 512)
                latencies["serialize_us"].append((batch.sent - batch.start) / 1000)
                latencies["ops"].append(len(batch.items))
                counts["late_ops"] += p.additional(batch, batch.start)[0]
                if batch.sequence == 1:
                    continue
                prev = p.batches[batch.sequence - 2]
                n = sum(ts <= prev.ack for ts, kind in batch.items)
                counts["ready_at_ack"] += n
                counts["full_at_ack"] += int(n == len(batch.items))
                counts["partial_at_ack"] += int(0 < n < len(batch.items))
                counts["ready_push"] += sum(ts <= prev.ack and kind == 5 for ts, kind in batch.items)
                if n:
                    latencies["ack_to_send_us"].append((batch.sent - prev.ack) / 1000)
                    latencies["ready_age_ms"].append((prev.ack - batch.items[0][0]) / 1e6)
    return dict(**{k: totals[k] for k in ("entries", "payload", "requests", "operations", "reserved_items", "reserve",
                                         "response", "push", "other", "rejected")}, **counts,
                mixed_entries=sum(v for k, v in groups.items() if "+" in k),
                maintenance_only=groups["other"], kinds=" ".join(f"{k}={v}" for k, v in sorted(membership.items())),
                **{k: v for key, vals in latencies.items() for k, v in distribution(key, vals).items()})


def sources(root):
    pids, clients, series = {}, defaultdict(set), []
    for line in (root / "resident.jsonl").read_text().splitlines():
        row = json.loads(line)
        if "group" not in row:
            continue
        series.append((row["start"], row["group"]["retrans"], row["group"]["throttled_usec"]))
        for pid, proc in row["nodes"].items():
            for a, b in proc.get("ports", []):
                if not b:
                    require(pids.setdefault(pid, a) == a, "port changed")
                else:
                    clients[b, a].add(pid)
    require(len(pids) == 3, "missing node pids")
    return pids, clients, series


def classify(labels):
    if labels and labels <= RAFT:
        return "raft"
    if labels == {"batch"}:
        return "producer"
    if not labels:
        return "unknown"
    if len(labels) == 1:
        return next(iter(labels))
    return "mixed"


def local_batches(root):
    probes = [read_probe(p) for p in sorted((root / "probes").glob("node-*.csv"))]
    require(len(probes) == 3, "missing replica")
    for stage, name, a, b, accepted, delivered, _ in intervals(root):
        if accepted:
            row = dict(run=root.name, part=stage, step=name, accepted=accepted, delivered=delivered)
            try:
                row.update(grouping(probes, a, b))
            except ValueError as exc:
                if not str(exc).startswith("Missing replica for "):
                    raise
                row["coverage_error"] = str(exc)
            yield "mac-batches", row


def analyze(root):
    stats = json.loads((root / "flow-stats.json").read_text())
    require(not stats["kernel_drops"] and not stats["invalid"], "capture losses")
    pids, clients, series = sources(root)
    classes, probes, http = defaultdict(set), [], []
    for path in sorted((root / "probes").glob("node-*.csv")):
        pid = path.stem.split("-")[1]
        probe = read_probe(path)
        probes.append(probe)
        for ts, kind, duration, server, client, fields in probe[0]:
            if kind == "http":
                if server in pids.values():
                    require(pids[pid] == server, "node ID mismatch")
                    classes[server, client].add(fields[0])
                http.append((ts, server, fields[0], fields[1], duration))
    require(len(probes) == 3, "missing replica")
    with (root / "flows.csv").open() as stream:
        flows = list(csv.DictReader(stream))
    for stage, name, a, b, accepted, delivered, res in intervals(root):
        low, high = math.ceil(a * 10), math.floor(b * 10)
        require(stats["first"] < low < high < stats["last"], "truncated capture")
        base = dict(run=root.name, part=stage, step=name)
        count = defaultdict(Counter)
        nodes = defaultdict(Counter)
        private = Counter()
        peaks = Counter()
        requests = defaultdict(list)
        for t, server, label, status, ms in http:
            if low <= t * 10 < high:
                requests[server, label, status].append(ms)
        for f in flows:
            tick = int(f["tick"])
            if not low <= tick < high:
                continue
            src, dst = int(f["sport"]), int(f["dport"])
            values = Counter({k: int(f[k]) for k in NET})
            if dst not in pids.values() and src not in pids.values():
                port = dst or src
                label = "gateway" if port == 31020 else "function" if port == 31080 else "node_http"
                count[label, "request" if dst else "response"].update(values)
                continue
            reply = src in pids.values()
            key = (src, dst) if reply else (dst, src)
            group = classify(classes[key])
            client = pids[next(iter(clients[key]))] if len(clients[key]) == 1 else -1
            server = key[0]
            category = "self_" + group if server == client else group
            count[category, "response" if reply else "request"].update(values)
            source, dest = (server, client) if reply else (client, server)
            nodes[source, category, "tx"].update(values)
            nodes[dest, category, "rx"].update(values)
            private.update(values)
            if category == "raft":
                peaks[tick] += values["frames"]
        for (port, category, direction), data in sorted(nodes.items()):
            yield "by-node", dict(**base, port=port, kind=category, direction=direction, **data)
        for (category, direction), data in sorted(count.items()):
            yield "by-flow", dict(**base, kind=category, direction=direction, **data)
        for (port, label, code), values in sorted(requests.items()):
            yield "rpc", dict(**base, port=port, kind=label, status=code, count=len(values),
                              **distribution("ms", values))
        def total(group, metric):
            return sum(count[group, d][metric] for d in ("request", "response"))
        def delta(i):
            x, y = [min(series, key=lambda row: abs(row[0] - t))[i] for t in (a, b)]
            return y - x
        row = dict(**base, seconds=(high - low) / 10, accepted=accepted, delivered=delivered,
                   drops=stats["kernel_drops"], invalid=stats["invalid"], partial_lines=sum(p[2] for p in probes),
                   kernel_minus_read=stats["kernel_packets"] - stats["received"], retrans=delta(1),
                   throttled_ms=delta(2) / 1000, private_B=private["frames"], raft_TCP_B=total("raft", "payload"),
                   raft_IP_B=total("raft", "ipv4"), raft_frame_B=total("raft", "frames"),
                   raft_packets=total("raft", "packets"), raft_peak_B_s=max(peaks.values(), default=0) * 10,
                   producer_B=total("producer", "frames"), mixed_B=total("mixed", "frames"),
                   unattributed_B=total("unknown", "frames"), unknown_tx=sum(v["frames"] for (p, k, d), v in nodes.items()
                                                                              if p == -1 and d == "tx"))
        if accepted:
            row.update(grouping(probes, a, b))
        yield "traffic", row


if __name__ == "__main__":
    reports = defaultdict(list)
    for folder in sys.argv[2:]:
        base = Path(folder)
        reader = local_batches if (base / "plan").read_text().split()[1] == "mac" else analyze
        for label, record in reader(base):
            reports[label].append(record)
    for label, records in reports.items():
        save(Path(sys.argv[1]) / (label + ".csv"), records)
