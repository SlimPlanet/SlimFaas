#!/usr/bin/env bash
set -eu
test "$(cat "$R/fixed")" = "$(git rev-parse HEAD)"
test -z "$(git status --porcelain)"
test "$(cat "$R/fixed")" = 3eb751470cad54cc165b6b8fa58353d510c5b906
driver=benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0
shasum -a 256 "$R/final/SlimFaas" "$driver/SlimFaas.Benchmarks.dll" "$R/worker/Fibonacci.dll" \
  .bin/run-admission-backlog.py .bin/queue_depth*.py tests/SlimFaas.Tests/Local/chaos_function.py \
  .bin/test-slimdata-local-chaos.py "$R/series.sh" "$R/boundaries.sh" "$R/pack.py" \
  docs/reliability/2026-12-31/depth/space.sh > "$R/frozen.sha256"
find "$driver" "$R/worker" -type f | LC_ALL=C sort | while read -r file;do shasum -a 256 "$file";done > "$R/dependency.sha256"
shasum -a 256 -c "$R/frozen.sha256"
