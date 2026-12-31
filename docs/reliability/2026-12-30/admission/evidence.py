"""Derived summaries of instrumented processes, official comparisons and recovery ledgers."""
from collections import Counter, defaultdict
import csv
import json
from pathlib import Path
import statistics
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "platform"))
from review import matrix, save, controls

MIB = 2**20


def records(path):
    with path.open() as stream:
        return [json.loads(line) for line in stream if line.endswith("\n")]


def cpu(value):
    out = 0
    for part in value.split(":"):
        out = 60*out + float(part)
    return out


def resources(root):
    platform = json.loads((root / "config.json").read_text())["environment"]
    host = records(root.parent / (root.name + "-host.jsonl"))
    for watch in sorted(root.glob("watch-http-*")):
        local = records(watch / "host.jsonl")
        vm = records(watch / "vm.jsonl")
        a, b = local[0]["time"], local[-1]["time"]
        row = dict(campaign=root.name, role=watch.name[19:], seconds=b-a,
                   host_min_GiB=min(x["host"] for x in local)/2**30, vm_min_GiB=min(x["vm"] for x in local)/2**30,
                   interrupted=(watch / "INCOMPLETE").exists())
        data = [x for x in host if a <= x["utc"] <= b and "disk" in x]
        if len(data) >= 2:
            dt = data[-1]["utc"]-data[0]["utc"]
            ticks = [y-x for x, y in zip(data[0]["ticks"], data[-1]["ticks"])]
            if sum(ticks):
                row["host_cores"] = 14*(1-ticks[2]/sum(ticks))
            for suffix in ("Read", "Write"):
                def delta(k):
                    field = f"{k} ({suffix})"
                    return data[-1]["disk"][field] - data[0]["disk"][field]
                ops = delta("Operations")
                row["host_" + suffix + "_IOPS"] = ops/dt
                row["host_" + suffix + "_MiB_s"] = delta("Bytes")/dt/MIB
                row["host_" + suffix + "_ms"] = delta("Total Time")/ops/1e6 if ops else None
        if len(vm) >= 2:
            dt = vm[-1]["vm_time"]-vm[0]["vm_time"]
            change = [int(y)-int(x) for x, y in zip(vm[0]["io"].split(), vm[-1]["io"].split())]
            for i, label in ((0, "vm_read"), (4, "vm_write")):
                row[label + "_IOPS"] = change[i]/dt
                row[label + "_MiB_s"] = change[i+2]*512/dt/MIB
                row[label + "_ms"] = change[i+3]/change[i] if change[i] else None
            def stalls(entry):
                return int(entry["pressure"].splitlines()[0].split("total=")[1])
            row["vm_some_memory_stall_s"] = (stalls(vm[-1])-stalls(vm[0]))/1e6
            ticks = [int(y)-int(x) for x, y in zip(vm[0]["cpu"].split()[1:9], vm[-1]["cpu"].split()[1:9])]
            row["vm_cores"] = 7*(1-(ticks[3]+ticks[4])/sum(ticks))
        groups = defaultdict(list)
        for sample in local if platform == "macos" else vm:
            if platform == "macos":
                for pid, (role, rss, cost, _) in sample["processes"].items():
                    groups[role, pid].append((cpu(cost), rss/1024, 0, 0))
            else:
                for pid, (role, boot, cost, rss, read, written) in sample["procs"].items():
                    groups[role, pid, boot].append((cost, rss/MIB, read/MIB, written/MIB))
        indexes = Counter()
        for key, values in groups.items():
            label = key[0]
            indexes[label] += 1
            if label == "node":
                label += str(indexes[label])
            elif indexes[label] != 1:
                label = "scale_targets"
            label += "_"
            row[label + "cores"] = row.get(label + "cores", 0) + (values[-1][0]-values[0][0])/(b-a)
            row[label + "peak_MiB"] = max(row.get(label + "peak_MiB", 0), max(x[1] for x in values))
            if platform != "macos":
                for i, direction in ((2, "read"), (3, "write")):
                    field = label + direction + "_MiB"
                    row[field] = row.get(field, 0) + values[-1][i]-values[0][i]
        if "host_cores" in row:
            accounted = sum(v for k, v in row.items() if k.endswith("_cores") and k not in ("host_cores", "vm_cores"))
            row["other_host_cores_est"] = row["host_cores"] - (accounted if platform == "macos" else row["vm_cores"])
        yield row


def recovery(folder, run):
    report = json.loads((folder / "report.json").read_text())
    events = records(folder / "client.jsonl")
    requests = {r["id"]: r for r in events if r.get("kind") == "async" and r["event"] == "accepted"}
    uncertain = {r["id"] for r in events if r.get("kind") == "async" and r["event"] == "unknown"}
    observed = [r for f in (folder / "receipts").glob("*.jsonl") for r in records(f)
                if r.get("event") == "completed" and r.get("status") == 200]
    good, mismatch = Counter(), 0
    for r in observed:
        if r["id"] in requests:
            sent = requests[r["id"]]
            headers = {k.lower(): v for k, v in sent["headers"].items()}
            if (r["sha256"] != sent["sha256"] or r["bytes"] != sent["bytes"] or
                    r["element_id"] != headers.get("slimfaas-element-id")):
                mismatch += 1
            else:
                good[r["id"]] += 1
    return dict(run=run, passed=report["passed"], all_accepted=report["accepted"], all_unknown=report["unknown"],
                async_202=len(requests), async_unknown=len(uncertain),
                unknown_completed=len(uncertain.intersection(r["id"] for r in observed)), matched=len(good),
                missing=len(set(requests)-good.keys()), redelivered=sum(good.values())-len(good), mismatch=mismatch,
                **{r["phase"] + "_s": r["full_recovery_seconds"] for r in report["results"]
                   if "full_recovery_seconds" in r})


def summarize(work, out):
    post = work / "post"
    roots = [work / n for n in ("macab", "macba", "pab", "pba", "kab")]
    final = [post / n for n in ("longretry", "wide64", "large64")]
    # The first BAAB is complete. Its repetition tripped the guard. Publish only its completed
    # comparisons with a separate INCOMPLETE campaign label and never resume an interrupted role.
    with tempfile.TemporaryDirectory() as tmp:
        view = Path(tmp) / "kba"
        view.mkdir()
        (view / "config.json").symlink_to(work / "kba/config.json")
        (view / "http-attempt-1").symlink_to(work / "kba/http-attempt-1")
        (view / "matrix.json").write_text(json.dumps(dict(verdict="INCOMPLETE")))
        checks = [dict(block=block, start=x, end=y, verdict=d["verdict"], failures=json.dumps(d["Failures"]))
                  for block, x, y, d in controls(view)]
        save(view.parent / "kba-review/controls.csv", checks)
        matrix(roots + [view] + final, out)
    save(out / "resources.csv", [row for root in roots + [work / "kba", work / "kbr", post / "long64"] + final
                                 for row in resources(root)])
    save(out / "recovery.csv", [recovery(work / n / "recovery" if n.startswith("net") else work / n, n)
                               for n in ["r16", "r64", "net4b", "net64", "final16", "final64", "fixedr16", "fixedr64"]])
    copies = []
    for label in ["copies0", "copytest0", "copytest1", "copytest2", "readycheck0", "readycheck1", "readycheck2"]:
        output = work / label
        results = json.loads((output / "report.json").read_text())
        rows = records(output / "responses.jsonl")
        copies.append(dict(run=label, **results, status503=sum(r["status"] == 503 for r in rows),
                           http_median_ms=statistics.median(r["elapsed_s"] * 1000 for r in rows)))
    save(out / "copies.csv", copies)


if __name__ == "__main__":
    summarize(Path(sys.argv[1]).resolve(), Path(sys.argv[2]))
