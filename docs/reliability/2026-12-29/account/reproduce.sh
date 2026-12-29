#!/usr/bin/env bash
# From the repository root, select one campaign and a fresh absolute W.
set -eu -o pipefail
here=$(cd "$(dirname "$0")" && pwd)
previous="$here/../../2026-12-28/final/replay"
test -d "${W:?Choose an absolute output directory}"
test ! -e artifacts/platform-measurement.json
case "$W" in /*) ;; *) exit 2 ;; esac
sha=4e63871b67436d5210a934504bccc9d8abf838a1
name=$1
case "$name" in
  prepare)
    bash "$previous/prepare.sh" driver
    mv "$W/driver" "$W/plain"
    src="$W/source-driver"
    python3 -B "$here/idle.py" "$src"
    (cd "$src"
     dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true)
    cp -R "$src/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0" "$W/driver"
    src="$W/source-immediate"
    mkdir "$src"
    git archive 741cd725 src/SlimData src/SlimFaas Directory.Build.props Directory.Build.targets \
      Directory.Packages.props .editorconfig global.json eng benchmarks tools/SlimFaas.MemoryLab \
      client/dotnet | tar xf - -C "$src"
    python3 -B "$here/../slots/driver.py" "$src"
    (cd "$src"
     dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true)
    cp -R "$src/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0" "$W/immediate"
    for role in guard meter; do
      src="$W/source-$role"
      mkdir "$src"
      git archive "$sha" src/SlimData src/SlimFaas Directory.Build.props Directory.Build.targets \
        Directory.Packages.props .editorconfig global.json eng | tar xf - -C "$src"
      if test "$role" = meter; then python3 -B "$here/ledger.py" "$src"; fi
      (cd "$src"
       dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
         -p:SkipClientAppBuild=true -p:SourceRevisionId="$sha" -o "$W/$role")
      shasum -a 256 "$W/$role/SlimFaas"
    done
    exit 0 ;;
  quiet|short|continuous|cycles) role=guard ;;
  counted|countedShort) role=meter ;;
  *) exit 2 ;;
esac
test ! -e "$W/$name"
unset SLIMFAAS_PROBES
if test "$role" = meter; then
  export SLIMFAAS_PROBES="$W/$name-probes"
  mkdir "$SLIMFAAS_PROBES"
fi
export SLIMFAAS_SLOT_RATE=1900
python3 - "$sha" "$name" "$role" <<'PY'
import json
import os
from pathlib import Path
import sys

w = Path(os.environ["W"])
sha, name, role = sys.argv[1:]
exe = str(w / role / "SlimFaas")
tool = "immediate" if name in ("continuous", "short", "countedShort", "cycles") else "driver"
driver = str(w / tool / "SlimFaas.Benchmarks.dll")
config = dict(environment="macos", benchmark=driver, compare_command=["dotnet", driver],
              memorylab=str(w / "memory/SlimFaas.MemoryLab.dll"),
              workload_args=["--duration", "12", "--warmup", "3", "--repetitions", "1",
                             "--payload-bytes", "4096", "--concurrency", "256",
                             "--async-paced-messages", "60" if name in ("short", "countedShort") else "600"],
              before=exe, after=exe, before_commit=sha, after_commit=sha,
              after_settings={"wal-chunk-bytes": 32768})
with (w / (name + ".json")).open("x") as stream:
    json.dump(config, stream, indent=2)
PY
sampler=host_usage
if test "$name" = cycles; then sampler=host_cycles; fi
python3 -B "$here/$sampler.py" "$W" > "$W/$name-host.jsonl" &
watcher=$!
trap 'kill "$watcher" 2>/dev/null || true' EXIT
status=0
caffeinate -i python3 .bin/run-platform-matrix.py --config "$W/$name.json" \
  --blocks http --output "$W/$name" || status=$?
kill "$watcher" || true
trap - EXIT
touch "$W/$name/.keep"
test -s "$W/$name/matrix.json"
tool=driver
case "$name" in short|continuous|countedShort|cycles) tool=immediate ;; esac
dotnet "$W/$tool/SlimFaas.Benchmarks.dll" report --campaign "$W/$name" --output "$W/$name/publication.md"
python3 "$previous/windows.py" "$W/$name"
python3 -B "$here/../slots/measure.py" "$W/$name" "$W/$name-review/slots.csv"
python3 -B "$here/audit.py" "$W/$name" "$W/$name-review"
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
        dest = root.parent / (root.name + "-review") / (block.name + "-control-" + left)
        verdict = compare(config, first, second, dest)
        print(block.name, left, right, verdict["verdict"], verdict.get("Failures"))
PY
exit "$status"
