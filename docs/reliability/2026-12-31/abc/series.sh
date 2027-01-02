#!/usr/bin/env bash
# Execute from a frozen checkout. Use a new name to retain interrupted trials.
set -eu -o pipefail
export QUEUE_WATCH_VM=1
: "${R:?use an absolute output directory}"
D=benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll
runtime="$R/final/SlimFaas"
run_depth() {
    local name=$1 mode=$2 count=$3
    shift 3
    test ! -f artifacts/platform-measurement.json
    test -z "$(podman ps -q)"
    test "$(git rev-parse HEAD)" = "$(cat "$R/fixed")"
    test "$(sysctl -n hw.pagesize)" = 16384
    shasum -a 256 -c "$R/frozen.sha256" > "$R/$name.hashes"
    bash docs/reliability/2026-12-31/depth/space.sh "$name" 82850000000
    echo "$name" > "$R/phase"
    caffeinate -i python3 -B .bin/run-admission-backlog.py --depth --runtime "$runtime" --driver "$D" \
      --output "$R/$name" --messages "$count" --payload-bytes 128 --concurrency 32 --timeout 7200 \
      --snapshot-mode "$mode" "$@" >"$R/$name.log" 2>&1 || { tail -12 "$R/$name.log"; return 1; }
    jq -e .passed "$R/$name/status.json"
    jq -c '[.mode,.received,.fill_s,.restart_s,.drain_s]' "$R/$name/feature-results.json"
}
for trial in "$@"; do
    base=${trial%-*}
    tag=${trial##*-}
    case "$base" in
      isolated) run_depth "$trial" "$tag" 1000000 ;;
      mixed) run_depth "$trial" "$tag" 1000000 --traffic-worker "$R/worker/Fibonacci.dll" ;;
      quick) run_depth "$trial" "$tag" 10000 ;;
      control-*)
        if test "$tag" = old; then
            runtime="$R/before/SlimFaas"
            run_depth "$trial" A 1000 --traffic-worker "$R/worker/Fibonacci.dll" --metrics-control --legacy-control
            runtime="$R/final/SlimFaas"
        else
            run_depth "$trial" "$tag" 1000 --traffic-worker "$R/worker/Fibonacci.dll" --metrics-control
        fi
        jq -c '[.RequestsPerSecond,.P99Ms,.TtfbP99Ms,.Integrity]' "$R/$trial/control/admission.json" ;;
      *) exit 2 ;;
    esac
    bash docs/reliability/2026-12-31/depth/space.sh "$trial-end" 82850000000
done
