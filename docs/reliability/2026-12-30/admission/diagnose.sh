#!/usr/bin/env bash
# W contains the frozen driver, MemoryLab and a runtime named by the second argument.
set -eu -o pipefail
T=$(cd "$(dirname "$0")" && pwd)
name=$1
runtime=$2
export INTAKE_PLAN=$3
shift 3
[[ "$name" =~ ^[a-z0-9]+$ ]]
test ! -e artifacts/platform-measurement.json
mkdir "$W/$name"
touch "$W/$name/.keep"
export SLIMFAAS_PROBES="$W/$name"
printf '%s\n' "$runtime" "$INTAKE_PLAN" "$@" > "$W/$name/plan"
env |grep -Ei '^(SlimFaas__Async|SlimData__Files__|ClusterFile[s]?__)' >> "$W/$name/plan" || true
status=0
caffeinate -i python3 -B "$T/watch.py" "$W/watch-$name" --seconds 1800 --reserve "${INTAKE_RESERVE:-4}" -- \
    python3 -B "$T/isolate.py" "$W/$name" python3 -B "$T/local.py" \
    --runtime "$W/$runtime/SlimFaas" --benchmark "$W/intake2/SlimFaas.Benchmarks.dll" \
    --memorylab "$W/memory/SlimFaas.MemoryLab.dll" --output "$W/$name/workload" \
    --source-commit "$(cat "$W/$runtime.commit")" --suite http --duration 12 --warmup 0 \
    --repetitions 1 --concurrency 16 --variant before --ordinal 1 --payload-bytes 4096 \
    --no-http-journal "$@" > "$W/$name.log" 2>&1 || status=$?
echo "$status" > "$W/$name.exit"
test ! -f artifacts/platform-measurement.json
(cd "$W/$name" && find . -type f -print0 | xargs -0 shasum -a 256) > "$W/$name.sha256"
python3 .bin/prune-benchmarks.py --days 30 |tee "$W/$name-prune.log"
if grep -q 'Dry run: 0 files' "$W/$name-prune.log";then python3 .bin/prune-benchmarks.py --days 30 --apply;fi
df -k .|tail -1
tail -6 "$W/$name/workload/workload.log" |cut -c1-160
exit "$status"
