#!/usr/bin/env bash
# Run from the repository root, using an unused name even on retry.
set -eu -o pipefail
export QUEUE_WATCH_VM=1
: "${R:?absolute output root required}"
driver=benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll
for name in "$@"; do
    mode=${name##*-}
    case "$mode" in A|B|C|D|E) ;; *) exit 2 ;; esac
    test ! -e "$R/$name" && test ! -e "$R/$name.log" && test ! -e "$R/$name.hashes" || exit 4
    test ! -f artifacts/platform-measurement.json
    test -z "$(podman ps -q)"
    test "$(git rev-parse HEAD)" = "$(cat "$R/fixed")"
    test "$(sysctl -n hw.pagesize)" = 16384
    worker=(--traffic-worker "$R/worker/Fibonacci.dll")
    options=()
    floor=82850000000
    case "$name" in
      isolated-*) count=1000000; floor=86228500000 ;;
      mixed-*) count=1000000; floor=86578500000; options=("${worker[@]}") ;;
      quick-*) count=10000 ;;
      control-*) count=1000; options=("${worker[@]}" --metrics-control) ;;
      *) exit 2 ;;
    esac
    bash docs/reliability/2026-12-31/depth/space.sh "$name" "$floor"
    shasum -a 256 -c "$R/frozen.sha256" > "$R/$name.hashes"
    echo "$name" > "$R/phase"
    caffeinate -i python3 -B .bin/run-admission-backlog.py --depth --runtime "$R/final/SlimFaas" \
      --driver "$driver" --output "$R/$name" --messages "$count" --payload-bytes 128 \
      --concurrency 32 --timeout 7200 --snapshot-mode "$mode" ${options[@]+"${options[@]}"} \
      >"$R/$name.log" 2>&1 || { tail -12 "$R/$name.log";exit 1; }
    jq -e .passed "$R/$name/status.json"
    if test "$count" = 1000; then
        jq -c '[.RequestsPerSecond,.P99Ms,.TtfbP99Ms,.Integrity]' "$R/$name/control/admission.json"
    else
        jq -c '[.mode,.received,.fill_s,.restart_s,.drain_s,.traced_publications]' "$R/$name/feature-results.json"
    fi
    python3 -B "$R/pack.py" "$R/$name"
    bash docs/reliability/2026-12-31/depth/space.sh "$name-end" 82850000000
done
