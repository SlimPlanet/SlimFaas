#!/usr/bin/env bash
# Run one block, including the controller's own repeat rule and offline report.
set -eu -o pipefail
here=$(cd "$(dirname "$0")" && pwd)
name=$1
test -d "$W"
test ! -e artifacts/platform-measurement.json
test ! -e "$W/$name"
python3 - "$here/.." "$name" <<'PY'
import csv
import json
import os
import shlex
import sys
from pathlib import Path

w = Path(os.environ["W"]).resolve()

def row(name):
    with (Path(sys.argv[1]) / name).open() as stream:
        return next(r for r in csv.DictReader(stream) if r["campaign"] == sys.argv[2])

pair = row("verdicts.csv")
driver = str(w / "driver/SlimFaas.Benchmarks.dll")
config = dict(environment="macos", benchmark=driver, compare_command=["dotnet", driver],
              memorylab=str(w / "memory/SlimFaas.MemoryLab.dll"),
              workload_args=shlex.split(row("evidence.csv")["arguments"]))
for field, key in [("before", "baseline"), ("after", "candidate")]:
    role = pair[key]
    config[field] = str(w / role / "SlimFaas")
    config[field + "_commit"] = (w / (role + ".commit")).read_text().strip()
with (w / (sys.argv[2] + ".json")).open("x") as stream:
    json.dump(config, stream, indent=2)
PY
python3 "$W/host.py" watch > "$W/$name-host.jsonl" &
watcher=$!
trap 'kill "$watcher" 2>/dev/null || true' EXIT
status=0
caffeinate -i python3 .bin/run-platform-matrix.py --config "$W/$name.json" --blocks http --output "$W/$name" || status=$?
kill "$watcher" || true
trap - EXIT
touch "$W/$name/.keep"
dotnet "$W/driver/SlimFaas.Benchmarks.dll" report --campaign "$W/$name" --output "$W/$name/publication.md"
python3 "$here/windows.py" "$W/$name"
exit "$status"
