# Replay the depth and recovery campaign

Run at repository root on an idle Apple Silicon machine with .NET 11,
Python 3.11+, jq, Podman and a dedicated running Podman machine. Use bash
for the scripts. Keep the two 80 GB floors in decimal bytes. Run one
measurement at a time with no concurrent build, trim or archival. Clear
inherited runtime and benchmark overrides. Use a new directory, fresh
volumes and a unique VM directory for each series. Retain every failed run.
These examples assume the frozen driver, MemoryLab, worker, sweep and
`74abd232` runtime from the [30 December replay](../../2026-12-30/admission/REPLAY.md)
and its [platform inputs](../../2026-12-30/platform/). Point W and A to
those prepared roots. The depth driver can run without the historical drivers.

## Local depth

```bash
set -eu -o pipefail
export N="$PWD/docs/reliability/2026-12-31"
export Q="$PWD/docs/reliability/2026-12-30/platform"
export T="$PWD/docs/reliability/2026-12-30/admission"
export A="$PWD/artifacts/lts-398-platform-20261230"
export W="$PWD/artifacts/lts-398-admission-20261230"
export DEPTH_VM_RUN=d$(date -u +%Y%m%d%H%M%S)
export R="$PWD/artifacts/lts-398-depth-$DEPTH_VM_RUN"
mkdir "$R"
touch "$R/.keep"
cp "$N/depth/space.sh" "$R/space"
git rev-parse HEAD > "$R/fixed"
python3 -B "$N/depth/prepare_controls.py" "$R/controls"
bash "$R/space" build 84300000000
dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true
dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
  -p:IlcGenerateDgmlFile=false -p:IlcGenerateMstatFile=false \
  -p:DebugType=none -p:DebugSymbols=false -p:SkipClientAppBuild=true -o "$R/final"
shasum -a 256 "$R/final/SlimFaas" \
  benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll > "$R/final.sha"
export QUEUE_WATCH_VM=1
depth_run() {
  local name=$1 count=$2 size=$3
  shift 3
  test ! -f artifacts/platform-measurement.json
  test -z "$(podman ps -q)"
  shasum -a 256 -c "$R/final.sha"
  bash "$R/space" "$name" 80550000000
  caffeinate -i python3 -B .bin/run-admission-backlog.py --depth \
    --runtime "$R/final/SlimFaas" --output "$R/$name" --messages "$count" \
    --payload-bytes "$size" --concurrency 32 --timeout 7200 "$@"
  jq -e .passed "$R/$name/status.json"
}
for n in 10 50 100 250 500 1000; do
  depth_run s$n "$((1000*n))" 128 --incremental
done
for n in 10 50 100 250 500 1000; do
  depth_run k$n "$((1000*n))" 4096 --incremental || {
    test ! -f "$R/k$n/guard.ready" && grep -q '^volume budget' "$R/k$n/INCOMPLETE" || exit 1
    break
  }
done
depth_run m1 64 1048576 --incremental
depth_run m2 48 2097152 --incremental
depth_run mix 400 4096 --mixed --incremental
depth_run plain 640 65536 --durable-files
depth_run onlya 640 65536 --adaptive-high-bytes 2097152
depth_run onlys 640 65536 --durable-files --incremental
depth_run both 640 65536 --adaptive-high-bytes 2097152 --incremental
depth_run w50 50000 128 --incremental --wal-chunk-bytes 65536
depth_run wk50 50000 4096 --incremental --wal-chunk-bytes 65536
```

The initial s/k/m/w and 640-message roles used the `9ad695fd` runtime
tree. The later `depth_run k250retry 250000 4096 --incremental` used
`535ef0dc` on new state after the disk preflight passed. Use a private
`git archive` of a selected revision to build it separately
for an exact repeat. For the r10/r50/r100 control build `fb5d2ba6` and
its matching driver, omit `--incremental` and pass the driver using
`--driver`. Preserve the binary and input hashes. Use `535ef0dc` for the
post-fix Linux jobs and historical controls. An earlier build of the
same runtime may have a different hash due to embedded source revision.
A new run at the current commit must record its own identity.
Use `python3 -B .bin/prune-benchmarks.py --days 30` after shutdown.
Inspect any nonempty selection before applying. These campaigns applied
the retention script only with an empty selection.

## Faults and controls

```bash
bash "$N/depth/controls.sh" chaos 0
bash "$N/depth/controls.sh" chaos 65536
bash "$N/depth/controls.sh" matrix histab ab 4096 16,64,128 12
bash "$N/depth/controls.sh" matrix histba ba 4096 16,64,128 12
bash "$N/depth/controls.sh" metrics sseab ab
bash "$N/depth/controls.sh" metrics sseba ba
bash "$N/depth/controls.sh" matrix bigab ab 2097152 1,16 5
bash "$N/depth/controls.sh" matrix bigba ba 2097152 1,16 5
```

The Mac fault series used the pre-job-fix runtime and production snapshot
settings. The matrix runs the official comparator and both same-build
comparisons, preserving failed numerics. Read `matrix.json` and
`*-review/controls.csv` even if the wrapper exported the reports successfully.
The first seeded Podman fault used `9ad695fd` and the `d58bb527` harness.
The subsequent fault pairs used the repaired runtime. The container script
uses a new private 128 MiB tmpfs, both safety markers and a separate output
mount. It copies the retained job and data state on exit. Never substitute
a host directory or shared mount for the fault filesystem.

```bash
bash "$N/depth/stage.sh"
for run in fault2 fault3 fault4; do bash "$N/depth/container.sh" "$run"; done
for run in faultci2 faultci3 faultprod; do bash "$N/depth/container.sh" "$run"; done
bash "$N/depth/container.sh" l10 --messages 10000 --payload-bytes 128
bash "$N/depth/container.sh" l50 --messages 50000 --payload-bytes 4096
bash "$N/depth/container.sh" lw50 --messages 50000 --payload-bytes 4096 --wal-chunk-bytes 65536
bash "$N/depth/container.sh" fixed10 --messages 10000 --payload-bytes 4096 --wal-chunk-bytes 65536
```

The original Linux l10/l50/lw50 series used the pre-fix image mount.
The 15-second `faultci1` control used `535ef0dc`. Stage `8bd1d35e` with
a new VM directory for `faultci2`, `faultci3` and `faultprod`. The CI
profile keeps the accelerated fault triggers, uses the regular snapshot
writer and adds API smoke and full restart. The production variant uses
the default runtime triggers and incremental writer. Only the dedicated
fault profiles use a small tmpfs. The Actions runner uses isolated ext4.
Confirm the immutable Podman image ID against `$A/diag-id`. The stage
script verifies the separately mounted binaries and Python fixtures.
The seven-CPU VM shares a sparse disk with macOS. Leave extra space for
temporary growth and exports. The guard checks the host independently.
The intentional tmpfs is excluded from the backing-device floor.

## Endurance and export

Use the frozen `4e63871b` sweep diagnostic on both platforms. Keep the
reference, diagnostic and product binaries separate. The scripts explicitly
set 65,536-byte chunks on fresh storage, check all three markers and require
the expected send count, unique receipts and no failures. Use the same
shell environment as above. If an attempt was interrupted, choose a new
name and include the earlier failure in the monitor export.

```bash
mkdir "$R/endure"
cp "$R/fixed" "$R/endure/runtime.commit"
cp "$R/controls/watch.py" "$R/endure/watch.py"
cp "$N/depth/after.sh" "$R/endure/after.sh"
cp "$N/depth/endurance.sh" "$R/endure/run.sh"
bash "$N/depth/steady.sh" init
bash "$N/depth/steady.sh" mac short ten half
bash "$N/depth/steady.sh" linux short ten half
python3 -B "$N/depth/collect.py" "$R" "$R/review"
python3 -B "$N/depth/summary.py" "$R" "$R/review"
```

The steady workload uses 256 senders with no HTTP journal. Arrival time
precedes consumption of the target body. Schedule lag uses the same slot
ledger as the December replay. Each phase has its own output. The wrapper
trims unused blocks inside the dedicated VM only after the container stops.
A stopped series is absent from rates and present in the monitor export.
Keep raw evidence locally and publish the compact CSVs.

```bash
dotnet test -c Release -p:SkipClientAppBuild=true
python3 -B .bin/test-queue-depth.py
python3 -B .bin/test-admission-benchmarks.py
python3 -B .bin/test-local-chaos-harness.py
python3 -B .bin/check-sonar-benchmark-boundary.py
```
