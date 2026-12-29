#!/usr/bin/env bash
# Run one campaign from the repository root. W must be a fresh absolute directory.
set -eu -o pipefail
here=$(cd "$(dirname "$0")" && pwd)
previous="$here/../../2026-12-28/final/replay"
test -d "${W:?Choose an absolute output directory}"
test ! -e artifacts/platform-measurement.json
case "$W" in /*) ;; *) exit 2 ;; esac

if test "$1" = prepare; then
  bash "$previous/prepare.sh" driver final
  mv "$W/driver" "$W/plain"
  src="$W/source-driver"
  python3 -B "$here/../slots/driver.py" "$src"
  (cd "$src"
   dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true)
  cp -R "$src/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0" "$W/driver"
  for role in yield overlap guard; do
    sha=$(awk -F, -v role="$role" '$8 == role { print $7; exit }' "$here/builds.csv")
    test -n "$sha"
    echo "$sha" > "$W/$role.commit"
    src="$W/source-$role"
    mkdir "$src"
    git archive "$sha" src/SlimData src/SlimFaas Directory.Build.props Directory.Build.targets \
      Directory.Packages.props .editorconfig global.json eng benchmarks tools/SlimFaas.MemoryLab \
      client/dotnet tests/SlimFaas.Tests samples/Fibonacci | tar xf - -C "$src"
    if test "$role" != guard; then
      patch -d "$src" -p1 < "$here/$role.diff"
      (cd "$src"
       dotnet test tests/SlimFaas.Tests -c Release -p:SkipClientAppBuild=true \
         --filter FullyQualifiedName~Refill_after_a_confirmed_group)
    fi
    (cd "$src"
     dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
       -p:SkipClientAppBuild=true -p:SourceRevisionId="$sha" -o "$W/$role")
    shasum -a 256 "$W/$role/SlimFaas"
  done
  exit 0
fi

name=$1
test ! -e "$W/$name"
unset SLIMFAAS_PROBES
rate=$(python3 - "$here/builds.csv" "$name" <<'PY'
import csv
import json
import os
import sys
from pathlib import Path

w = Path(os.environ["W"])
with open(sys.argv[1]) as stream:
    before, after = [row for row in csv.DictReader(stream) if row["campaign"] == sys.argv[2]]
rate = int(before["target_s"])
repeated = before["profile"] == "repeated"
driver = str(w / ("driver" if rate else "plain") / "SlimFaas.Benchmarks.dll")
config = dict(environment="macos", benchmark=driver, compare_command=["dotnet", driver],
              memorylab=str(w / "memory/SlimFaas.MemoryLab.dll"),
              workload_args=["--duration", "1" if repeated else "12", "--warmup", "1" if repeated else "3",
                             "--repetitions", "6" if repeated else "1",
                             "--payload-bytes", "4096", "--concurrency", "256" if rate else "64",
                             "--async-paced-messages", "60" if rate or repeated else "300"])
for row in (before, after):
    variant, role = row["variant"], row["binary"]
    config[variant] = str(w / role / "SlimFaas")
    sha = (w / (role + ".commit")).read_text().strip()
    if sha != row["source"] or int(row["target_s"]) != rate:
        raise ValueError("Source or rate mismatch")
    config[variant + "_commit"] = sha
    if row["wal_bytes"] != "16384":
        config[variant + "_settings"] = {"wal-chunk-bytes": int(row["wal_bytes"])}
with (w / (sys.argv[2] + ".json")).open("x") as stream:
    json.dump(config, stream, indent=2)
print(rate)
PY
)
export SLIMFAAS_SLOT_RATE=$rate
tool=plain
if test "$rate" != 0; then tool=driver; fi
python3 "$W/host.py" watch > "$W/$name-host.jsonl" &
watcher=$!
trap 'kill "$watcher" 2>/dev/null || true' EXIT
status=0
caffeinate -i python3 .bin/run-platform-matrix.py --config "$W/$name.json" \
  --blocks http --output "$W/$name" || status=$?
kill "$watcher" || true
trap - EXIT
touch "$W/$name/.keep"
test -s "$W/$name/matrix.json"
dotnet "$W/$tool/SlimFaas.Benchmarks.dll" report --campaign "$W/$name" --output "$W/$name/publication.md"
python3 "$previous/windows.py" "$W/$name"
python3 - "$W/$name" <<'PY'
import json
import runpy
import sys
from pathlib import Path

root = Path(sys.argv[1])
config = json.loads((root / "config.json").read_text())
compare = runpy.run_path(".bin/run-platform-matrix.py")["compare_http"]
for block in sorted(root.glob("http-attempt-*")):
    for left, right in (("1-before", "4-before"), ("2-after", "3-after")):
        first, second = (block / role / "workload" for role in (left, right))
        hashes = [json.loads((p / "parameters.json").read_text())["runtime_sha256"]
                  for p in (first, second)]
        if hashes[0] != hashes[1]:
            raise ValueError("Same-binary control mismatch")
        dest = root.parent / (root.name + "-review") / (block.name + "-control-" + left)
        verdict = compare(config, first, second, dest)
        print(block.name, left, right, verdict["verdict"], verdict.get("Failures"))
PY
if test "$rate" != 0; then
  python3 -B "$here/../slots/measure.py" "$W/$name" "$W/$name-review/slots.csv"
fi
exit "$status"
