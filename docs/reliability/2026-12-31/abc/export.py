"""Recompute compact results from retained depth and admission journals."""
import csv
from datetime import datetime
from collections import Counter
import json
from pathlib import Path
import runpy
import sys

legacy = runpy.run_path("docs/reliability/2026-12-31/depth/collect.py")
read, samples = legacy["load"], legacy["samples"]
root, out = map(Path, sys.argv[1:3])
out.mkdir(exist_ok=True, parents=True)
rows = {name: [] for name in ("capacity", "evidence", "nodes", "phases", "slots", "alignment", "streams", "probes", "http", "controls", "space", "boundaries")}


def percentile(values, p):
    values = sorted(values)
    return round(values[(len(values) * p - 1) // 100], 5) if values else None


def audit_capacity(run, data):
    rates = legacy["summarize"](run, data)
    for pattern in ("accepted.csv", "receipts/*.jsonl", "feature-results.json", "guard.jsonl",
                    "samples.jsonl", "streams.jsonl", "probes.jsonl"):
        for path in sorted(run.glob(pattern)):
            rows["evidence"].append(dict(run=run.name, source=pattern, sha256=legacy["sha"](path),
                                         bytes=path.stat().st_size))
    rates["payload_mix"] = rates.pop("mixed")
    rates.pop("adaptive")
    rates.pop("incremental")
    rates["mode"] = data["mode"]
    rates["profile"] = run.name.split("-")[0]
    if "release-ready" in data:
        rates.update(legacy["arrivals"](run, data["messages"], data["release-ready"]["time"]))
    for pct in (50,95,99):
        rates[f"release_p{pct}_s"] = rates.pop(f"after_restore_p{pct}_s")
    rows["capacity"].append(rates)
    for row in legacy["nodes"](run, data | {"restored": data.get("release-ready", data["restored"])}):
        start = "empty" if row["window"] == "full" else "release-ready" if "release-ready" in data else "restored"
        i = row["node"]
        a, b = [data[p]["nodes"][i] for p in (start, row["window"])]
        row.update(pid=int(b["pid"]), mode="ABC"[int(b["slimdata_snapshot_mode"])], gateway=b["gateway"],
                   wal_B=data[row["window"]]["disk"][i]["chunk"])
        if a["pid"] != b["pid"] or row["mode"] != data["mode"] or row["wal_B"] != 16384:
            raise ValueError(f"{run}: invalid node boundary")
        for field in ("overlap_entries", "waits", "block_writers", "clone_attempts", "clones", "compared_bytes"):
            key = "slimdata_snapshot_" + field + "_total"
            row[field] = int(b[key] - a[key])
        row["fallbacks"] = row["clone_attempts"] - row["clones"]
        row["write_B"] = int(row["write_B"])
        row["avg_writer_ms"] = round(1000 * (row["serialize_seconds"] + row["flush_seconds"] +
                                           row["publish_seconds"]) / row["published"], 3)
        rows["nodes"].append(row)
    for end, start in (("empty", None), ("full", "empty"), ("checkpoint", "full"), ("restored", None),
                       ("release-ready", "restored"), ("drained", "release-ready" if "release-ready" in data else "restored")):
        if end not in data:
            continue
        for i, b in enumerate(data[end]["nodes"]):
            disk = data[end]["disk"][i]
            a = data[start]["nodes"][i] if start else {}
            row = dict(run=run.name, node=i, phase=end, epoch=data[end]["time"], pid=b["pid"],
                       gateway=b["gateway"], mode="ABC"[int(b["slimdata_snapshot_mode"])],
                       ready=int(b["slimfaas_function_queue_ready_items"]),
                       in_flight=int(b["slimfaas_function_queue_in_flight_items"]),
                       retry=int(b["slimfaas_function_queue_retry_pending_items"]),
                       files=disk["files"], disk_B=disk["allocated"], snapshot_B=disk["snapshots"],
                       wal_B=disk["chunk"], heap_B=int(b["slimdata_process_managed_heap_bytes"]),
                       rss_B=int(b["process_working_set_bytes"]), applied=int(b["slimdata_raft_applied_log_index"]))
            for key, v in b.items():
                if (key.endswith("_total") and key.startswith(("slimdata_snapshot_", "slimdata_process_"))) or key == "kernel_write_bytes":
                    row[key.removeprefix("slimdata_snapshot_").removesuffix("_total")] = round(v - a.get(key, 0), 7)
            rows["phases"].append(row)
    if "checkpoint" not in data:
        return
    for s in samples(run / "slots.jsonl"):
        rows["slots"].append(dict(run=run.name, phase=s["phase"], ports="/".join(map(str,s["ports"])),
            busy=sum(m["worker_queue_depth"] for m in s["workers"]),
            blocks=sum(m["demo_kv_cache_blocks"] for m in s["workers"])))
    states = list(samples(run / "streams.jsonl"))
    held = [s for s in states if s.get("held")]
    if len(held) != 3 or any([(v["Lag"],v["WaitingForCallbackCount"],v["RetryScheduledCount"])
                             for v in s["states"]] != [(0,0,0),(1,1,0),(1,0,1)] for s in held):
        raise ValueError(f"{run}: stream held states")
    if len(list(samples(run / "slots.jsonl"))) != 4:
        raise ValueError(f"{run}: missing worker slot proof")
    snapshot = next(s for s in states if s["phase"] == "snapshot")
    late = next(s for s in states if s["phase"] == "late")
    callback = next(s for s in states if s["phase"] == "restored")
    for folder in sorted(run.glob("depth-*")):
        receipts = [r for f in folder.glob("receipts-*.jsonl") for r in samples(f) if r["event"] == "completed"]
        counts = Counter(r["status"] for r in receipts)
        rows["streams"].append(dict(run=run.name, function=folder.name,
            published=sum("accepted" in s for s in states), completed=len(receipts), ok=counts[200], deferred=counts[202],
            retryable=counts[500], held_indexes="/".join(map(str, snapshot["after"])),
            before_lag=held[1]["states"][["depth-ack","depth-callback","depth-retry"].index(folder.name)]["Lag"],
            restored_lag=held[2]["states"][["depth-ack","depth-callback","depth-retry"].index(folder.name)]["Lag"],
            final_lag=states[-1]["states"][["depth-ack","depth-callback","depth-retry"].index(folder.name)]["Lag"],
            callback=callback["callback"] if folder.name == "depth-callback" else "",
            late=late["callback"] if folder.name == "depth-callback" else "",
            retained=states[-1]["retained"], expired=states[-1]["expired"]))
    for s in samples(run / "probes.jsonl"):
        for p in s["probes"]:
            events = p["events"]
            rows["probes"].append(dict(run=run.name, phase=s["phase"], kind=p["kind"], behavior=p["behavior"],
                port=p["port"], status=p["status"], outcome=p["outcome"], first_byte_ms=p.get("first_ms"),
                first_event_ms=events[0] if events else "", gap1_ms=events[1]-events[0] if len(events)>1 else "",
                gap2_ms=events[2]-events[1] if len(events)>2 else "", duration_ms=p["ms"]))


def audit_http(run):
    phases = {}
    records = list(samples(run / "samples.jsonl"))
    for sample in records:
        nodes = sample["nodes"]
        if len(set(n["pid"] for n in nodes)) != 3:
            raise ValueError("Invalid process identity")
        for i, n in enumerate(nodes):
            if n["gateway"] != 30121+i or n.get("slimdata_process_id", n["pid"]) != n["pid"]:
                raise ValueError("Invalid process mapping")
    for path in sorted(run.glob("*/admission.json")):
        a = read(path)
        phase = path.parent.name.split("-")[0]
        if phase == "control":
            rows["controls"].append(dict(run=run.name, count=a["Count"], rps=a["RequestsPerSecond"],
                p99_ms=a["P99Ms"], first_byte_p99_ms=a["TtfbP99Ms"], failures=a["Failures"],
                integrity=a["Integrity"], cpu_ms_op=a["Resources"]["CpuMillisecondsPerMessage"],
                peak_B=a["Resources"]["PeakWorkingSetBytes"], raft_op=a["Resources"]["RaftEntriesPerMessage"],
                **{f"gc{g}": a["Counters"].get('system_runtime_dotnet_gc_collections{gc_heap_generation="gen%d"}' % g)
                   for g in range(3)}, snapshots="/".join(str(int(n.get("slimdata_snapshot_published_total",0)))
                   for n in records[-1]["nodes"]), runtime=next(iter(read(run / "inputs.json")["hashes"].values()))))
        elif phase in ("fill", "drain"):
            begin = datetime.fromisoformat(a["StartedUtc"].replace("Z", "+00:00")).timestamp()
            observed = [r for r in records if begin <= r["time"] <= begin + a["Seconds"]]
            published = [sum(n["slimdata_snapshot_published_total"] for n in r["nodes"]) for r in observed]
            rows["alignment"].append(dict(run=run.name, window=path.parent.name, seconds=a["Seconds"],
                samples=len(observed), publications=int(published[-1]-published[0]) if observed else None,
                writing=sum(any(n["slimdata_snapshot_in_progress"] for n in r["nodes"]) for r in observed),
                **{f"gc{g}": a["Counters"].get('system_runtime_dotnet_gc_collections{gc_heap_generation="gen%d"}' % g)
                   for g in range(3)}))
        result = phases.setdefault(phase, [0, []])
        result[0] += a["Seconds"]
        result[1].extend(a["Samples"])
    for phase, (seconds, requests) in sorted(phases.items()):
        for route in sorted(set(r["Route"] for r in requests)):
            group = [r for r in requests if r["Route"] == route]
            codes = Counter(r["Status"] for r in group)
            part = dict(run=run.name, phase=phase, route=route, count=len(group), offered_s=len(group)/seconds,
                ok=codes[200]+codes[202], rejected=codes[429], server_errors=sum(v for k,v in codes.items() if k>=500),
                transport=codes[0], failed=sum(r["Error"] is not None for r in group))
            for metric in ("FirstByte", "FirstEventMs", "EventGapMs", "Latency"):
                values = [r[metric] for r in group if r["Error"] is None and r.get(metric) is not None]
                for pct in (50, 95, 99):
                    part[f"{metric.removesuffix('Ms')}_p{pct}_ms"] = percentile(values, pct)
            rows["http"].append(part)


for status in sorted(root.glob("*/status.json")):
    run = status.parent
    if not (run / "guard.jsonl").exists():
        continue
    passed = read(status)["passed"]
    rows["space"].append(dict(run=run.name, passed=passed, **legacy["guard"](run / "guard.jsonl")))
    if not passed:
        continue
    data = read(run / "feature-results.json")
    if data["messages"] == 1_000_000 and "drained" in data:
        audit_capacity(run, data)
    if data["size"] >= 1048576:
        rows["boundaries"].append(dict(run=run.name, received=data["received"], passed=data["Integrity"],
            **{phase: "/".join(str(d["files"]) for d in data[phase]["disk"]) for phase in ("full","restored","drained")}))
    if run.name.startswith(("mixed-", "control-")) and not run.name.startswith("control-pre-"):
        audit_http(run)
for key, records in rows.items():
    if records:
        with (out / (key + ".csv")).open("w") as stream:
            writer = csv.DictWriter(stream, fieldnames=list(dict.fromkeys(k for r in records for k in r)), lineterminator="\n")
            writer.writeheader()
            writer.writerows(records)
        print(key, len(records))
