"""Descriptive ratios and paired numerical screens. Keep same-build failures visible."""
import csv
from pathlib import Path
import sys

out = Path(sys.argv[1])


def load(name):
    with (out / (name + ".csv")).open() as stream:
        return {r["run"]: r for r in csv.DictReader(stream)}


def save(name, data):
    with (out / (name + ".csv")).open("w") as stream:
        writer = csv.DictWriter(stream, fieldnames=data[0].keys(), lineterminator="\n")
        writer.writeheader()
        writer.writerows(data)


def ratios(left, right, metrics):
    return {k: round(100 * (float(right[k])/float(left[k])-1), 4) for k in metrics}


capacity = load("capacity")
screens = []
for profile in ("isolated", "mixed"):
    for pair in ("AB", "BC", "AC"):
        a, b = [capacity[profile + "-" + m] for m in pair]
        screens.append(dict(profile=profile, reference=a["mode"], candidate=b["mode"],
            **ratios(a, b, ("fill_s", "restart_s", "drain_s", "accepted_s", "drained_s",
                            "http_p50_ms", "http_p95_ms", "http_p99_ms"))))
save("percent", screens)
controls = {int(k.split("-")[1]): v for k,v in load("controls").items() if "pre" not in k}
checks = []
limits = dict(rps=-10, p99_ms=10, first_byte_p99_ms=10, cpu_ms_op=20, peak_B=10, raft_op=100)
for group in ((1,2,3,4), (5,6,9,10), (6,7,8,9), (5,7,8,10), (11,12,13,14), (15,16,17,18), (19,20,21,22)):
    i,j,k,l = group
    for first, last in ((i,j),(i,k),(l,j),(l,k),(i,l),(j,k)):
        if first not in controls or last not in controls:
            continue
        a, b = controls[first], controls[last]
        changes = ratios(a,b,limits)
        exceeded = [key for key, value in changes.items() if value < limits[key] and key == "rps"
                    or value > limits[key] and key != "rps"]
        checks.append(dict(group="-".join(map(str, group)), first=a["run"], second=b["run"],
                           same=a["runtime"] == b["runtime"] and a["run"].split("-")[-1] == b["run"].split("-")[-1],
                           **changes, exceeded=" ".join(exceeded)))
save("control-deltas", checks)
