"""Replay both same-runtime controls for each ABBA or BAAB with the official comparator."""
import csv
import json
from pathlib import Path
import runpy
import sys

compare = runpy.run_path(".bin/run-platform-matrix.py")["compare_http"]
root = Path(sys.argv[1]).resolve()
cfg = json.loads((root / "config.json").read_text())
out = root.parent / (root.name + "-review")
out.mkdir()
with (out / "controls.csv").open("x", newline="") as stream:
    writer = csv.writer(stream, lineterminator="\n")
    writer.writerow(["block", "start", "end", "runtime", "verdict", "failures"])
    for block in sorted(root.glob("http-attempt-*")):
        for x, y in (("1-before", "4-before"), ("2-after", "3-after")):
            a, b = [block / p / "workload" for p in (x, y)]
            hashes = {json.loads((p / "parameters.json").read_text())["runtime_sha256"] for p in (a, b)}
            if len(hashes) != 1 or None in hashes:
                raise ValueError(f"{x} and {y} use different runtimes")
            result = compare(cfg, a, b, out / (block.name + "-" + x))
            writer.writerow([block.name, x, y, hashes.pop(), result["verdict"], json.dumps(result.get("Failures"))])
