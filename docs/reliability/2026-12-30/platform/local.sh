#!/bin/sh
# Execute inside a disposable Linux network namespace with a new XFS evidence volume.
set -eu
runtime=/app/SlimFaas
if [ "$1" = meter ];then
    runtime=/meter/SlimFaas
    export SLIMFAAS_PROBES=/evidence/probes
    mkdir "$SLIMFAAS_PROBES"
    /flows lo >/evidence/flows.csv 2>/evidence/flow-stats.json &
    probe=$!
    trap 'kill -TERM "$probe"; wait "$probe"' EXIT
    set -- python3 /study/resident.py /evidence "$runtime" python3 /src/.bin/run-platform-workload.py
else
    set -- python3 /src/.bin/run-platform-workload.py
fi
set -- "$@" --runtime "$runtime" --output /evidence/workload --source-commit "$SOURCE" \
  --benchmark /tools/sweep/SlimFaas.Benchmarks --memorylab /tools/memorylab/SlimFaas.MemoryLab \
  --suite http --duration 12 --warmup 0 --repetitions 1 --concurrency 256 --variant before --ordinal 1 --payload-bytes 4096
if [ "$WAL" != 4 ];then set -- "$@" --wal-chunk-bytes "$((WAL*1024))";fi
"$@"
