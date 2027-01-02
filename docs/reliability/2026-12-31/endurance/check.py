"""Verify the frozen 64 KiB endurance replays and export disk and scheduling results."""
import csv
from datetime import datetime
import hashlib
import json
from pathlib import Path
import struct
import sys


def load(path):
    return json.loads(path.read_text())


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def verify_samples(data):
    first = data["InitialSnapshot"]["Nodes"]
    starts = {n["Node"]: n["ProcessStartTimeSeconds"] for n in first}
    assert len(starts) == 3 and all(starts.values())
    last = {n["Node"]: n for n in first}
    gaps = []
    for sample in data["Samples"] + [data["FinalProcessSnapshot"]]:
        nodes = sample["Nodes"]
        assert {n["Node"]: n["ProcessStartTimeSeconds"] for n in nodes} == starts
        for n in nodes:
            prev = last[n["Node"]]
            assert n["CpuSeconds"] >= prev["CpuSeconds"]
            t = datetime.fromisoformat(n["CapturedAtUtc"]) - datetime.fromisoformat(prev["CapturedAtUtc"])
            gaps.append(t.total_seconds())
            last[n["Node"]] = n
    final = data["FinalDiagnosticsSnapshot"]["Nodes"]
    assert {n["Node"]: n["ProcessStartTimeSeconds"] for n in final} == starts
    for n in final:
        before = next(v for v in first if v["Node"] == n["Node"])
        assert n["RaftEntries"] >= before["RaftEntries"]
    return round(max(gaps), 3)


def analyze(root):
    for line in (root / "preflight").read_text().splitlines():
        start, name, host, vm = line.split()
        role = root / name
        if not role.is_dir():
            continue
        watch = root / ("watch-" + name)
        work = role / "workload"
        spec = load(work / "parameters.json")
        args = spec["arguments"]
        assert (args["wal_chunk_bytes"], int(args["payload_bytes"]), int(args["concurrency"])) == (65536, 4096, 256)
        assert not args["http_journal"]
        markers = list(work.rglob("slimdata-chunk-size"))
        assert len(markers) == 3 and all(p.read_text().strip() == "65536" for p in markers)
        driver = next(v for k, v in spec["driver_files"].items() if k.endswith("SlimFaas.Benchmarks.dll"))
        samples = [json.loads(row) for row in (watch / "host.jsonl").read_text().splitlines()]
        floor = {k: min(r[k] for r in samples) for k in ("host", "vm")}
        assert min(int(host), int(vm), *floor.values()) > 80_000_000_000
        complete = load(work / "status.json")["passed"] and not (watch / "INCOMPLETE").exists()
        yield "disk", dict(run=name, utc=start, result="COMPLETE" if complete else "INCOMPLETE",
            host_before_B=host, host_min_B=floor["host"], vm_before_B=vm, vm_min_B=floor["vm"],
            samples=len(samples), markers=len(markers), source=spec["source_commit"],
            launcher=spec["runtime_sha256"], driver=driver, index_sha256=digest(root / (name + ".sha256")))
        if not complete:
            continue
        with (role / "rates.csv").open() as stream:
            for row in csv.DictReader(stream):
                prefix = work / ("part-%02d" % int(row["part"]))
                report = load(prefix.with_suffix(".json"))
                rec = report["AsyncDelivery"]
                target = int(row["requested_s"])
                count = target * int(row["duration_s"])
                assert rec["UniqueCount"] == rec["Count"] == count == report["Completed"] == int(row["sent"])
                assert sum(rec["Received"].values()) == count
                assert rec["DuplicateCount"] == report["AsyncMissing"] == report["Failed"] == 0
                slots = delayed = 0
                with prefix.with_suffix(".ticks").open("rb") as f:
                    while block := f.read(24 * 8192):
                        for issued, accepted, late_ns in struct.iter_unpack("<qqq", block):
                            assert issued > 0 and accepted >= issued
                            slots += 1
                            delayed += late_ns * target >= 1_000_000_000
                assert slots == count
                row["late_slots"] = delayed
                row["late_over_one_interval_pct"] = round(delayed * 100 / count, 3)
                row["max_process_sample_gap_s"] = verify_samples(report["AsyncResources"])
                yield "rates", row


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run with assertions enabled")
    output = Path(sys.argv[2])
    results = list(analyze(Path(sys.argv[1])))
    for label in ("disk", "rates"):
        rows = [r for key, r in results if key == label]
        with (output / (label + ".csv")).open("w", newline="") as stream:
            writer = csv.DictWriter(stream, fieldnames=rows[0].keys(), lineterminator="\n")
            writer.writeheader()
            writer.writerows(rows)
