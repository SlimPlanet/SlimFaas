#!/usr/bin/env bash
# Run from the repository root with W set to a fresh absolute directory.
set -eu -o pipefail
here=$(cd "$(dirname "$0")" && pwd)
previous="$here/../../2026-12-28/final/replay"
test -d "${W:?Choose an absolute output directory}"
test ! -e artifacts/platform-measurement.json
case "$W" in /*) ;; *) exit 2 ;; esac

case "$1" in
  prepare)
    bash "$previous/prepare.sh" driver fast final
    for role in dfast dfinal storage; do
      base=final
      overlay=instrument
      if test "$role" = dfast; then base=fast; fi
      if test "$role" = storage; then overlay=storage; fi
      cp "$W/$base.commit" "$W/$role.commit"
      sha=$(cat "$W/$role.commit")
      src="$W/source-$role"
      mkdir "$src"
      git archive "$sha" src/SlimData src/SlimFaas Directory.Build.props Directory.Build.targets \
        Directory.Packages.props .editorconfig global.json eng | tar xf - -C "$src"
      python3 -B "$here/$overlay.py" "$src"
      (cd "$src"
       dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
         -p:SkipClientAppBuild=true -p:SourceRevisionId="$sha" -o "$W/$role")
      shasum -a 256 "$W/$role/SlimFaas"
    done
    exit 0 ;;
  trace|geometry|wal64|wal32|replay) name=$1 ;;
  *) exit 2 ;;
esac

test ! -e "$W/$name"
unset SLIMFAAS_PROBES
if test "$name" = trace || test "$name" = geometry; then
  export SLIMFAAS_PROBES="$W/$name-probes"
  mkdir "$SLIMFAAS_PROBES"
fi
python3 - "$name" <<'PY'
import json
import os
import sys
from pathlib import Path

w = Path(os.environ["W"])
name = sys.argv[1]
before, after, size = {
    "trace": ("dfast", "dfinal", None),
    "geometry": ("storage", "storage", 65536),
    "wal64": ("final", "final", 65536),
    "wal32": ("final", "final", 32768),
    "replay": ("fast", "final", None),
}[name]
driver = str(w / "driver/SlimFaas.Benchmarks.dll")
config = dict(environment="macos", benchmark=driver, compare_command=["dotnet", driver],
              memorylab=str(w / "memory/SlimFaas.MemoryLab.dll"),
              workload_args=["--duration", "12", "--warmup", "3", "--repetitions", "1",
                             "--payload-bytes", "4096", "--concurrency", "64",
                             "--async-paced-messages", "300"])
for variant, role in (("before", before), ("after", after)):
    config[variant] = str(w / role / "SlimFaas")
    config[variant + "_commit"] = (w / (role + ".commit")).read_text().strip()
if size:
    config["after_settings"] = {"wal-chunk-bytes": size}
with (w / (name + ".json")).open("x") as stream:
    json.dump(config, stream, indent=2)
PY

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
dotnet "$W/driver/SlimFaas.Benchmarks.dll" report --campaign "$W/$name" --output "$W/$name/publication.md"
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
if test "$name" = trace || test "$name" = geometry; then
  extra=()
  if test "$name" = geometry; then extra=(--storage); fi
  python3 -B "$here/analyze.py" "$W/$name" "$SLIMFAAS_PROBES" "$W/$name-review" ${extra[@]+"${extra[@]}"}
fi
exit "$status"
