#!/usr/bin/env bash
# Run from the repository root with a fresh absolute output directory.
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
    src="$W/source-driver"
    python3 -B "$here/../slots/driver.py" "$src"
    (cd "$src"
     dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true)
    cp -R "$src/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0" "$W/immediate"
    for role in guard meter trial; do
      src="$W/src-$role"
      mkdir "$src"
      git archive "$sha" src/SlimData src/SlimFaas Directory.Build.props Directory.Build.targets \
        Directory.Packages.props .editorconfig global.json eng | tar xf - -C "$src"
      if test "$role" = meter; then python3 -B "$here/ready.py" "$src"; fi
      if test "$role" = trial; then
        git archive "$sha" tests/SlimData.Tests/MultiRateAdaptiveBatcherTests.cs | tar xf - -C "$src"
        patch -d "$src" -p1 < "$here/window.diff"
      fi
      (cd "$src"
       dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
         -p:SkipClientAppBuild=true -p:SourceRevisionId="$sha" -o "$W/$role")
      shasum -a 256 "$W/$role/SlimFaas"
    done
    exit 0 ;;
  short|continuous|countedShort) ;;
  *) exit 2 ;;
esac
test ! -e "$W/$name"
unset SLIMFAAS_PROBES
if test "$name" = countedShort; then
  export SLIMFAAS_PROBES="$W/$name-probes"
  mkdir "$SLIMFAAS_PROBES"
fi
export SLIMFAAS_SLOT_RATE=1900
python3 - "$sha" "$name" <<'PY'
import json
import os
from pathlib import Path
import sys

w = Path(os.environ["W"])
sha, name = sys.argv[1:]
diagnostic = name == "countedShort"
driver = str(w / "immediate/SlimFaas.Benchmarks.dll")
config = dict(environment="macos", benchmark=driver, compare_command=["dotnet", driver],
              memorylab=str(w / "memory/SlimFaas.MemoryLab.dll"),
              workload_args=["--duration", "12", "--warmup", "3", "--repetitions", "1",
                             "--payload-bytes", "4096", "--concurrency", "256",
                             "--async-paced-messages", "600" if name == "continuous" else "60"],
              before=str(w / ("meter" if diagnostic else "guard") / "SlimFaas"),
              after=str(w / ("meter" if diagnostic else "trial") / "SlimFaas"),
              before_commit=sha, after_commit=sha, after_settings={"wal-chunk-bytes": 32768})
if not diagnostic:
    config["before_settings"] = {"wal-chunk-bytes": 32768}
with (w / (name + ".json")).open("x") as stream:
    json.dump(config, stream, indent=2)
PY
python3 -B "$here/../account/host_usage.py" "$W" > "$W/$name-host.jsonl" &
watcher=$!
trap 'kill "$watcher" 2>/dev/null || true' EXIT
status=0
caffeinate -i python3 .bin/run-platform-matrix.py --config "$W/$name.json" \
  --blocks http --output "$W/$name" || status=$?
kill "$watcher" || true
trap - EXIT
touch "$W/$name/.keep"
test -s "$W/$name/matrix.json"
dotnet "$W/immediate/SlimFaas.Benchmarks.dll" report --campaign "$W/$name" --output "$W/$name/publication.md"
python3 "$previous/windows.py" "$W/$name"
python3 -B "$here/../slots/measure.py" "$W/$name" "$W/$name-review/slots.csv"
if test "$name" = countedShort; then
  python3 -B "$here/join.py" "$W/$name" "$W/$name-review"
else
  python3 -B "$here/../account/audit.py" "$W/$name" "$W/$name-review"
  python3 -B "$here/transition.py" "$W/$name" > "$W/$name-review/transition.csv"
fi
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
