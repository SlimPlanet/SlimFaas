import os
import csv
import pathlib
import statistics
import collections

w = pathlib.Path(os.environ["W"])
rows = collections.defaultdict(list)
for f in sorted((w / "steady-micro").glob("*.csv")):
    for r in csv.DictReader(f.open()):
        rows[(r["workload"], int(r["depth"]), r["shape"], r["variant"])].append(
            [float(v) for v in list(r.values())[5:]]
        )
with (w / "steady-micro-summary.csv").open("w") as stream:
    wr = csv.writer(stream, lineterminator="\n")
    wr.writerow(
        "workload,depth,shape,variant,n,visits,locks,gate_us,elapsed_us,alloc_b,cpu_us".split(",")
    )
    for key, vals in sorted(rows.items()):
        metrics = [round(statistics.median(col), 3) for col in zip(*vals)]
        wr.writerow([*key, len(vals), *metrics])
        if key[1] == 4096 or key[0] == "apply" and key[1] in (1, 16, 512) and key[2] == "identical":
            print(key, metrics)
