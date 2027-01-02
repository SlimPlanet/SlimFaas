"""Rebuild descriptive summaries from committed CSV files. The official gate remains authoritative."""
import csv
from collections import defaultdict
from pathlib import Path
import statistics
import sys
from review import save


SHORT = {"mac": ["m32", "m64"], "linux": ["l16", "l32", "l64"], "kind": ["k16", "kb32", "k64"]}


def load(folder, name):
    with (folder / (name + ".csv")).open() as stream:
        return list(csv.DictReader(stream))


def paired(rows):
    groups = defaultdict(dict)
    for r in rows:
        if r["shape"] in ("sync", "direct"):
            key = tuple(r[k] for k in ("platform", "campaign", "block", "role", "wal_KiB", "size", "c", "rep"))
            groups[key][r["shape"]] = r
    for key, group in groups.items():
        direct, sync = group["direct"], group["sync"]
        res = dict(zip(("platform", "campaign", "block", "role", "wal_KiB", "size", "c", "rep"), key))
        for metric in ("http_s", "http_P50_ms", "http_P95_ms", "http_P99_ms"):
            d, s = float(direct[metric]), float(sync[metric])
            res["direct_" + metric], res["sync_" + metric] = d, s
            if metric == "http_s":
                res["rate_ratio"] = s / d
            else:
                res["added_" + metric] = s - d
        yield res


def dispersion(rows):
    groups = defaultdict(list)
    for r in rows:
        if r["shape"] != "incomplete":
            key = tuple(r[k] for k in ("platform", "campaign", "wal_KiB", "shape", "size", "c"))
            groups[key].append(r)
    for key, roles in groups.items():
        res = dict(zip(("platform", "campaign", "wal_KiB", "shape", "size", "c"), key))
        res["roles"] = len(roles)
        res["blocks"] = len({r["block"] for r in roles})
        for metric in ("http_s", "delivered_s", "http_P99_ms", "arrival_P99_ms", "cpu_ms_op",
                       "entries_op", "peak_MiB", "alloc_B_op", "wal_start_MiB"):
            values = [float(r[metric]) for r in roles if r[metric]]
            if len(values) == len(roles):
                for label, fn in (("min", min), ("median", statistics.median), ("max", max)):
                    res[f"{metric}_{label}"] = fn(values)
        yield res


def network(folder):
    for platform, source, field, peak in (("linux", "traffic", "raft_frame_B", "raft_peak_B_s"),
                                          ("kind", "pod-traffic", "raft_frames", "peak_raft_B_s")):
        rpc = load(folder, "rpc" if platform == "linux" else "pod-rpc")
        for r in load(folder, source):
            run, step, seconds = r["run"], r["step"], float(r["seconds"])
            counts = defaultdict(int)
            for x in rpc:
                if x["run"] == run and x["part"] == r["part"]:
                    counts[x.get("kind") or x["label"]] += int(x["count"])
            total = int(r[field])
            row = dict(platform=platform, run=run, part=r["part"], step=step, seconds=seconds,
                       mean_B_s=total / seconds, peak_B_s=r[peak], raft_frames_B=total,
                       packets=r["raft_packets"], mean_B_packet=total / int(r["raft_packets"]),
                       **{name: counts[name] for name in ("appendRpc", "heartbeat", "snapshotRpc", "election",
                                                         "otherRaft", "batch", "metrics")})
            for k in ("accepted", "delivered"):
                if int(r[k]):
                    row["B_" + k] = total / int(r[k])
            yield row


def decision(folder):
    checks = load(folder, "checks")
    traffic = {(r["run"], r["step"]): r for r in network(folder)}
    admission = load(folder, "admission")
    for x in load(folder, "rates"):
        if x["step"] != "1900x12":
            continue
        platform, size = x["platform"], x["wal_KiB"]
        native = "16" if platform == "mac" else "4"
        candidate = size != native
        names = [name for name in SHORT[platform] if not candidate or name.endswith(size)]
        official = [r for r in checks if r["campaign"] in names]
        aa = [r for r in official if r["pair"].startswith("2-after" if candidate else "1-before")]
        decisions = {r["campaign_result"] for r in official if r["campaign_result"]}
        if not aa or (candidate and len(decisions) != 1):
            raise ValueError(f"Missing control or inconsistent result for {x['run']}")
        row = dict(platform=platform, wal_KiB=size, native=int(not candidate), run=x["run"],
                   durable_max="unestablished", **{k: x[k] for k in (
                       "requested_s", "sent_s", "http_s", "delivered_s", "http_P50_ms", "http_P95_ms", "http_P99_ms",
                       "arrival_P50_ms", "arrival_P95_ms", "arrival_P99_ms", "cpu_ms_op", "alloc_B_op", "peak_MiB",
                       "end_MiB", "peak_outstanding", "entries_op", "snapshot_last_max_ms", "drain_s", "late_P99_ms")},
                   controls_pass=sum(r["verdict"] == "PASS" for r in aa), controls=len(aa),
                   short_result=decisions.pop() if candidate else "INCONCLUSIVE")
        if platform == "mac":
            sample = [float(r["sse_p99_ms"]) for r in admission if r["mode"] == "Default" and r["wal_KiB"] == size]
            if sample:
                row["default_sse_p99_ms"] = statistics.median(sample)
        else:
            run = "n" + size if platform == "linux" else ("kn32b" if size == "32" else "kn" + size)
            row.update(traffic_run=run, raft_frame_B_op=traffic[run, x["step"]]["B_accepted"])
        yield row


if __name__ == "__main__":
    source, output = map(Path, sys.argv[1:])
    roles = load(source, "roles")
    save(output / "sync.csv", list(paired(roles)))
    save(output / "dispersion.csv", list(dispersion(roles)))
    save(output / "network.csv", list(network(source)))
    save(output / "decision.csv", sorted(decision(source), key=lambda r: (r["platform"], int(r["wal_KiB"]))))
