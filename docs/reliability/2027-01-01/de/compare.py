"""Recompute descriptive deltas and numerical screens for the two mirrored series."""
from collections import Counter
import csv
from pathlib import Path
from statistics import mean
import sys

out = Path(sys.argv[1])


def load(name):
    with (out / (name + ".csv")).open() as stream:
        return list(csv.DictReader(stream))


def save(name, records):
    with (out / (name + ".csv")).open("w") as stream:
        writer = csv.DictWriter(stream, fieldnames=list(dict.fromkeys(k for r in records for k in r)),
                                lineterminator="\n")
        writer.writeheader()
        writer.writerows(records)


def totals(group, key):
    return sum(float(row[key]) for row in group)


def ratio(a, b, keys):
    return {k: round(100 * (float(b[k]) / float(a[k]) - 1), 4) for k in keys if float(a[k])}


def screen(changes, limits):
    return ' '.join(k for k, limit in limits.items()
                    if (changes[k] < limit if limit < 0 else changes[k] > limit))


writers, nodes, phases = map(load, ("writers", "nodes", "phases"))
inputs = load("capacity")
assert len({r["runtime"] for r in inputs}) == len({r["driver"] for r in inputs}) == 1
totals_by_run = []
for r in inputs:
    run = r["run"]
    live = [p for p in phases if p["run"] == run and p["phase"] != "empty"]
    order = "forward" if int(run.split("-")[1][:2]) <= 5 else "reverse"
    info = dict(run=run, profile=r["profile"], mode=r["mode"], order=order)
    for k in ("fill_s", "restart_s", "drain_s", "active_s", "cycle_s", "accepted_s", "drained_s",
              "http_p50_ms", "http_p95_ms", "http_p99_ms", "release_p50_s", "release_p95_s", "release_p99_s"):
        info[k] = float(r[k])
    for end, window in (("full", "fill"), ("drained", "drain")):
        w = [s for s in writers if s["run"] == run and (s["generation"] == "drained") == (end == "drained")]
        n = [s for s in nodes if s["run"] == run and s["window"] == end]
        assert len(w) == len(n) == 3
        assert {int(s["gateway"]) for s in n} == {30121, 30122, 30123}
        for key in ("cpu_ms_op", "allocated_B_op", "write_B", "serialize_seconds", "flush_seconds",
                    "publish_seconds", "wait_seconds", "published", "disk_B"):
            info[window + "_" + key] = round(totals(n, key), 6)
        info[window + "_rss_B"] = int(w[0]["concurrent_window_peak_B"])
        for key in ("attempted", "cloned", "comparisons", "misses", "compared_B", "reused_B",
                    "FallBack", "Resume", "Sequential", "PeriodicProbe"):
            info[window + "_trace_" + key] = int(totals(w, key))
        start = "empty" if end == "full" else "release-ready" if r["profile"] == "mixed" else "restored"
        def applied(phase):
            return max(int(p["applied"]) for p in phases if p["run"] == run and p["phase"] == phase)
        info[window + "_raft_op"] = (applied(end) - applied(start)) / int(r["count"])
    for key in ("serialize_seconds", "flush_seconds", "publish_seconds", "restore_seconds", "wait_seconds",
                "kernel_write_bytes", "slimdata_process_cpu_seconds", "slimdata_process_allocated_bytes"):
        info["cycle_" + key] = round(totals(live, key), 6)
    totals_by_run.append(info)
save("totals", totals_by_run)

profiles = ("isolated", "mixed")
pairs = ("AB", "BD", "DC", "BE", "CE", "DE")
limits = dict(accepted_s=-10, drained_s=-10, http_p99_ms=10, fill_cpu_ms_op=20, drain_cpu_ms_op=20,
              fill_rss_B=10, drain_rss_B=10, fill_raft_op=100, drain_raft_op=100)
comparisons, summaries = [], []
for profile in profiles:
    def group(mode):
        rows = [r for r in totals_by_run if r["profile"] == profile and r["mode"] == mode]
        assert [r["order"] for r in rows] == ["forward", "reverse"]
        return rows

    def average(mode):
        runs = group(mode)
        return {key: mean(x[key] for x in runs) for key in runs[0] if isinstance(runs[0][key], (int, float))}

    for mode in "ABCDE":
        summaries.append(dict(profile=profile, mode=mode, **average(mode)))
    for ref, test in pairs:
        for a, b in [(a, b) for a in group(ref) for b in group(test)] + [(average(ref), average(test))]:
            deltas = ratio(a, b, average(ref))
            comparisons.append(dict(profile=profile, reference=ref, candidate=test,
                                    left=a.get("run", "mean"), right=b.get("run", "mean"),
                                    exceeded=screen(deltas, limits) if "run" in a else "", **deltas))
save("means", summaries)
save("percent", comparisons)

controls = {int(row["run"].split("-")[1]): row for row in load("controls")}
limits = dict(rps=-10, p99_ms=10, first_byte_p99_ms=10, cpu_ms_op=20, peak_B=10, raft_op=100)
checks = []
for base in (0, 10):
    for i in range(1, 6):
        for j in range(i + 1, 6):
            if "ABDCE"[i-1] + "ABDCE"[j-1] not in pairs:
                continue
            for left in (i, 11-i):
                for right in (j, 11-j):
                    a, b = controls[base+left], controls[base+right]
                    changes = ratio(a, b, limits)
                    checks.append(dict(first=a["run"], second=b["run"], same=False,
                                       exceeded=screen(changes, limits), **changes))
        a, b = controls[base+i], controls[base+11-i]
        changes = ratio(a, b, limits)
        checks.append(dict(first=a["run"], second=b["run"], same=True,
                           exceeded=screen(changes, limits), **changes))
save("control-deltas", checks)
print(Counter((s["same"], bool(s["exceeded"])) for s in checks))
for c in comparisons:
    if c["exceeded"]:
        print(c["left"], c["right"], c["exceeded"])
