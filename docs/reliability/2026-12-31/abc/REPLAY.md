# Replay the three snapshot modes

Run from the root of a clean checkout on an idle Apple Silicon Mac with
16 KiB pages, APFS, the pinned .NET SDK, Python 3.11+, jq and a running
Podman machine without active workloads. Use bash. Keep the 80 GB decimal
reserve on both systems, plus enough space for all retained trials. Allow
additional margin for OS activity. The mixed C run approached that floor.
Keep ports 30120–30123, 30131–30133, 3362–3364 and 6100–6199 free.

The original root was `artifacts/lts-398-abc-20261231`. Use a new absolute
path for each replay. Save this directory of scripts outside the checkout
before switching a clean replay checkout between the named revisions.
Run the three publish commands below at their respective revisions.
Do not reset or switch a checkout containing ongoing work. Clear inherited
SlimData, SlimFaas, Workers and benchmark overrides before starting.

```bash
set -eu -o pipefail
export R="$PWD/artifacts/lts-398-abc-$(date -u +%Y%m%dT%H%M%SZ)"
mkdir "$R"
touch "$R/.keep"
cp -R docs/reliability/2026-12-31/abc "$R/scripts"
export QUEUE_WATCH_VM=1 NUGET_PACKAGES="$R/nuget"
D=benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll
publish_native() {
  dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
    -p:IlcGenerateDgmlFile=false -p:IlcGenerateMstatFile=false \
    -p:DebugType=none -p:DebugSymbols=false -p:SkipClientAppBuild=true -o "$R/$1"
}
git switch --detach d81cfedf28b182d68fc113587ee30e96eab83abe
publish_native before
git switch --detach ffdd7f2d40b8f9ed6099d4e0464cd253866e1320
dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true
git switch --detach 898b867b92e8aafbff1074d030c784339e19905e
publish_native trial
bash "$R/scripts/boundaries.sh" first trial
git switch --detach 28fa15060e38aa4708f1790c373985b7ff8f4645
git rev-parse HEAD > "$R/fixed"
dotnet test -c Release -p:SkipClientAppBuild=true
dotnet build tools/SlimFaas.MemoryLab -c Release
for suite in queue-depth admission-benchmarks local-chaos-harness local-chaos-evidence \
  sonar-benchmark-boundary platform-validation local-benchmark-host status-stream-benchmark
do
  python3 -B ".bin/test-$suite.py"
done
python3 -B .bin/check-sonar-benchmark-boundary.py
publish_native final
dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true
dotnet publish samples/Fibonacci -c Release -o "$R/worker"
shasum -a 256 "$R/final/SlimFaas" "$D" "$R/before/SlimFaas" "$R/worker/Fibonacci.dll" \
  .bin/run-admission-backlog.py .bin/queue_depth*.py tests/SlimFaas.Tests/Local/chaos_function.py \
  .bin/test-slimdata-local-chaos.py > "$R/frozen.sha256"
unset NUGET_PACKAGES
```

[SHA256SUMS](SHA256SUMS) records the actual frozen inputs. Resolve the
three publish paths relative to R and the other paths relative to the
repository. A new compilation may embed different paths or revision data.
Before removal the old binary was built directly from d81cfedf. For the
six boundary probes the driver was built from the changes committed as ffdd7f2d and the
runtime was 898b867b. The boundary driver hash was
`aac68ad67c88ba9bdf874453b00ff05aa924c700bd4241e86280358d15c90d36` and
the runtime hash was
`f6462b82a4488482cd93cc5b813adef1670f6b55759c58d59ebe7e6ad31f53dd`.
The original mixed pilots used the in-progress checkout before the freeze.
The first B pilot failed on receipt ordering. Repeat the corrected pilots
with the frozen binary as follows, using new output names.

```bash
for m in B C A; do
  python3 -B .bin/run-admission-backlog.py --depth --runtime "$R/final/SlimFaas" \
    --output "$R/small-$m" --messages 10000 --payload-bytes 128 --concurrency 32 \
    --timeout 240 --snapshot-mode "$m" --traffic-worker "$R/worker/Fibonacci.dll"
done
```

## Timed series

[series.sh](series.sh) contains the launch command and checks. It runs one
role at a time, verifies the commit, files, Podman state and native page
size and waits for each exit. The controller adds a separate resource
guard and requires newly created output directories. Leave WAL markers
absent on these volumes. Mode C is also available as `--incremental`.
The original runs used the following order.

```bash
bash "$R/scripts/series.sh" quick-A quick-B quick-C \
  isolated-A isolated-B isolated-C mixed-A mixed-B mixed-C \
  control-01-old control-02-A control-03-A control-04-old \
  control-05-A control-06-B control-07-C control-08-C control-09-B control-10-A
bash "$R/scripts/series.sh" control-11-A control-12-old control-13-old control-14-A \
  control-15-B control-16-C control-17-C control-18-B \
  control-19-A control-20-B control-21-B control-22-A
```

The original operator invoked the script separately per role and applied
verified transparent APFS compression to large completed journals between
million-message roles. The file contents were hashed before and after.
Keep enough space for uncompressed originals when using the commands above.
Retain all incomplete outputs. Resume only missing roles in a new root
with the same inputs and a new freeze manifest. Do not mix a fresh role
with earlier mismatched hashes.

The short controls use `--metrics-control --traffic-worker` with exactly
the same driver, 12,000 requests, 400 warm-up, concurrency 32, balanced
distribution and 50 ms delay. Only the starting binary also uses
`--legacy-control`. The simultaneous mixed tests use `--traffic-worker`
alone. Their C# driver runs 600 or 3,000 HTTP requests per window at
concurrency 16, rotating each of three routes over all three gateways.
Every command is recorded in inputs.json or traffic.jsonl. The Python
controller holds the measured queue, samples CPU and memory and verifies
receipts using an on-disk SQLite index. The receiver writes one journal
per process and flushes every receipt. Stream receipts and Fibonacci
journals have independent paths.

## Offline verification

Run the following after all measured processes exit. Keep the recorded
driver separate from the later reader. The [offline adapter](https://github.com/SlimPlanet/SlimFaas/commit/306d21c95f9e0b70a7925ce1eb0216f2cb572d4e)
changes only reporting and regression tests. On the original root it
read 262 rows and retained one gap for the failed pilot. That whole-root
verdict was INCONCLUSIVE. The six measured roles each had two OBSERVED
rows. OBSERVED records complete evidence and does not imply a performance
gate passed.

```bash
shasum -a 256 -c "$R/frozen.sha256"
cp -R "$(dirname "$D")" "$R/frozen-driver"
git switch --detach 306d21c95f9e0b70a7925ce1eb0216f2cb572d4e
export NUGET_PACKAGES="$R/nuget"
dotnet test -c Release -p:SkipClientAppBuild=true
dotnet "$D" report --campaign "$R" --output "$R/verified.md"
python3 -B "$R/scripts/export.py" "$R" "$R/export"
python3 -B "$R/scripts/comparisons.py" "$R/export"
python3 -B .bin/prune-benchmarks.py --days 30
# Inspect the preview first. Preserve active, pinned and failed runs.
python3 -B .bin/prune-benchmarks.py --days 30 --apply
```

The dedicated reader reuses the [historical depth reducer](../depth/collect.py).
`phases.csv` records process totals at empty and restored, then deltas
within the same generation. `nodes.csv` covers empty to full and the last
release barrier to drained. CPU includes background Raft work, monitoring
and any concurrent traffic. Rates use the actual producer and drain
stopwatches. RSS is sampled. `controls.csv` preserves paired controls.
`control-deltas.csv` uses percentage changes with the first column of
each pair as reference. No old runtime is inferred from low reuse.
`space.csv` also contains pilots and pre-freeze controls, excluded from
the six-role and 22-control tables.
