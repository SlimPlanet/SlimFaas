#!/usr/bin/env bash
set -eu
for size in 1048576 1048577 2097152; do
 for framing in known chunked; do
  out="$R/$1-$size-$framing"
  test "$framing" = known && chunk="" || chunk="--chunked"
  echo "$out"
  python3 -B .bin/run-admission-backlog.py --depth --runtime "$R/$2/SlimFaas" --output "$out" --payload-bytes "$size" --messages 6 --concurrency 3 --timeout 100 --durable-files $chunk > "$out.log" 2>&1 || { tail -12 "$out.log"; exit 1; }
  jq -c '[.Integrity,.received,[.full.disk[].files],[.restored.disk[].files],[.drained.disk[].files]]' "$out/feature-results.json"
 done
done
