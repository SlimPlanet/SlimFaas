"""Count one outgoing copy on each runtime pod veth. Join private flows to server RPC metadata."""
from collections import Counter, defaultdict
import csv
import json
from pathlib import Path
import re
import sys
from review import save
from traffic import intervals, grouping, classify, read_probe, distribution, NET, require
from audit import agree
import math


def retrans(path):
    header, data = [s.split() for s in path.read_text().splitlines() if s.startswith("Tcp:")]
    return int(data[header.index("RetransSegs")])


def analyze(root):
    peers = json.loads((root / "peers.json").read_text())
    ips = {ip: i for i, (_, ip, _) in enumerate(peers)}
    classes, rpc = defaultdict(set), defaultdict(list)
    probes, flows, rtts, stats = [], [], [], []
    retries = 0
    for i in range(3):
        file, = (root / f"state/data/slimfaas-{i}").glob("node-*.csv")
        probe = read_probe(file)
        probes.append(probe)
        for t, kind, duration, server, client, fields in probe[0]:
            if kind == "http":
                rpc[i, fields[0], fields[1]].append((t, duration))
                if server == 3262:
                    classes[i, client].add(fields[0])
        with (root / f"net{i}.csv").open() as stream:
            for f in csv.DictReader(stream):
                if f["src"] in ips and f["dst"] in ips:
                    require(ips[f["src"]] == i, "network source mismatch")
                    flows.append(f)
        stat = json.loads((root / f"net{i}.json").read_text())
        require(not stat["kernel_drops"] and not stat["invalid"], "capture losses")
        stats.append(stat)
        retries += retrans(root / f"snmp{i}-after") - retrans(root / f"snmp{i}-before")
        text = (root / f"ping{i}.txt").read_text()
        rtts.append(float(re.search(r"= [\d.]+/([\d.]+)/", text)[1]))
        tc = (root / f"tc{i}.txt").read_text()
        if re.search(r"dropped [1-9]", tc):
            raise ValueError(f"{root} qdisc drops")
        yield "pod-captures", dict(run=root.name, pod=i, next_peer_RTT_ms=rtts[-1], **stat)
    for part, step, a, b, ok, delivered, res in intervals(root):
        low, high = math.ceil(a * 10), math.floor(b * 10)
        require(all(s["first"] < low < high < s["last"] for s in stats), "incomplete capture")
        tag = dict(run=root.name, part=part, step=step)
        channels, peaks = defaultdict(Counter), Counter()
        for f in flows:
            t = int(f["tick"])
            if low <= t < high:
                src, dst = ips[f["src"]], ips[f["dst"]]
                sport, dport = int(f["sport"]), int(f["dport"])
                if 3262 not in (sport, dport):
                    continue
                reply = sport == 3262
                key = (src, dport) if reply else (dst, sport)
                label = classify(classes[key])
                channels[src, dst, label, "reply" if reply else "call"].update({k: int(f[k]) for k in NET})
                if label == "raft":
                    peaks[t] += int(f["frames"])
        totals = defaultdict(Counter)
        for (src, dst, label, direction), data in sorted(channels.items()):
            yield "pod-flows", dict(**tag, src=src, dst=dst, kind=label, direction=direction, **data)
            totals[label].update(data)
        for (server, label, status), rows in sorted(rpc.items()):
            times = [duration for t, duration in rows if low <= t * 10 < high]
            if times:
                yield "pod-rpc", dict(**tag, server=server, label=label, status=status,
                                      count=len(times), **distribution("ms", times))
        row = dict(**tag, seconds=(high - low) / 10, mean_RTT_ms=sum(rtts) / len(rtts),
                   accepted=ok, delivered=delivered, retrans_whole_run=retries, partial_lines=sum(p[2] for p in probes),
                   **{"raft_" + k: totals["raft"][k] for k in NET}, peak_raft_B_s=max(peaks.values(), default=0) * 10,
                   producer_B=totals["producer"]["frames"], mixed_B=totals["mixed"]["frames"],
                   unknown_B=totals["unknown"]["frames"])
        if ok:
            replicas = [p[1] for p in probes]
            copies = [e for entries in replicas for e in entries.values()
                      if a <= e[0] < b and e[5][2] == "1"]
            for entry in copies:
                agree(replicas, entry[3])
            row.update(duplicate_requests=sum(int(e[5][4]) for e in copies),
                       sequence_gaps=sum(int(e[5][5]) for e in copies))
            if row["duplicate_requests"] or row["sequence_gaps"]:
                row.update(grouping_valid=False, entries=len(copies), payload=sum(e[4] for e in copies))
            else:
                row.update(grouping_valid=True, **grouping(probes, a, b))
        yield "pod-traffic", row


if __name__ == "__main__":
    reports = defaultdict(list)
    for folder in sys.argv[2:]:
        for label, record in analyze(Path(folder)):
            reports[label].append(record)
    for label, records in reports.items():
        save(Path(sys.argv[1]) / (label + ".csv"), records)
