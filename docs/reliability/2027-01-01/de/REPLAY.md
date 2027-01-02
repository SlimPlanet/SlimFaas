# Replay the five Local writers

Use a clean checkout with no other workload. The commands below use Bash,
.NET SDK 11.0.101, Python 3.14.4, jq, caffeinate, APFS with 16 KiB pages
and an idle running Podman machine. Leave ports 30120–30123, 30131–30133,
3362–3364 and 6100–6199 free. Clear inherited SlimFaas, SlimData, Workers
and benchmark overrides. Maintain over 80 GB decimal free on both systems
plus room for the projected peak, all retained trials and unrelated
activity. The controller checks that budget, inodes, available RAM and
swap independently. Do not lower it to resume a run.

The [frozen manifest](SHA256SUMS) covers the binary, driver, worker and
scripts. [Dependency hashes](dependencies.sha256) cover the managed
outputs. `R/` in these files stands for the original absolute output
directory. A fresh compilation can embed different paths and revision
information. The same binaries must be used for all compared roles.
The [pilot hashes](pilot.sha256) are historical and listed in D then E
order. The B C D D C B pilots used 52d54e4a. The E pilots used the
in-progress writer before the final trace validator was added.
See the [pre-campaign decision](../../2026-12-31/de/decision.md).

## Preparation

Start on the report revision and save the scripts before switching this
clean replay checkout to the tested code. Use a new directory each time.

```bash
set -eu -o pipefail
export R="$PWD/artifacts/de-replay-$(date -u +%Y%m%dT%H%M%SZ)"
mkdir "$R"
cp docs/reliability/2027-01-01/de/{series.sh,boundaries.sh,freeze.sh,pack.py,export.py,compare.py,validate.py,tails.py} "$R/"
export QUEUE_WATCH_VM=1
export NUGET_PACKAGES="$R/nuget"
D=benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll

publish_native() {
  dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
    -p:IlcGenerateDgmlFile=false -p:IlcGenerateMstatFile=false \
    -p:DebugType=none -p:DebugSymbols=false -p:SkipClientAppBuild=true -o "$R/$1"
}

git switch --detach 52d54e4aa03491b6393efb5cc0bf0c2e82d2ba72
dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true
publish_native d
for tag in pilot-{10000,100000}-{01-B,02-C,03-D,04-D,05-C,06-B}; do
  n=${tag#pilot-}
  bash docs/reliability/2026-12-31/depth/space.sh "$tag" 82850000000
  caffeinate -i python3 -B .bin/run-admission-backlog.py --depth --runtime "$R/d/SlimFaas" \
    --driver "$D" --output "$R/$tag" --messages "${n%%-*}" --payload-bytes 128 \
    --concurrency 32 --timeout 7200 --snapshot-mode "${tag##*-}"
done

git switch --detach 3eb751470cad54cc165b6b8fa58353d510c5b906
git rev-parse HEAD > "$R/fixed"
dotnet build tools/SlimFaas.MemoryLab -c Release -p:SkipClientAppBuild=true
dotnet test -c Release -p:SkipClientAppBuild=true
for suite in queue-depth admission-benchmarks local-chaos-harness local-chaos-evidence \
  sonar-benchmark-boundary platform-validation local-benchmark-host status-stream-benchmark
do
  python3 -B ".bin/test-$suite.py"
done
python3 -B .bin/check-sonar-benchmark-boundary.py
dotnet publish samples/Fibonacci -c Release -o "$R/worker"
dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true
publish_native final
unset NUGET_PACKAGES
bash "$R/freeze.sh"
for n in 10000 100000; do
  caffeinate -i python3 -B .bin/run-admission-backlog.py --depth --runtime "$R/final/SlimFaas" \
    --driver "$D" --output "$R/epilot-$n-01-E" --messages "$n" --payload-bytes 128 \
    --concurrency 32 --timeout 7200 --snapshot-mode E
done
bash "$R/boundaries.sh" boundary final
```

The E pilot commands above exercise the frozen implementation. All six
Files controls use the Local durable-copy fixture. Use `--incremental`
as an alternative spelling for C. Leave the WAL override unset.

## Main runs and recovery

[series.sh](series.sh) rechecks inputs and capacity, then starts the
following controller with a new output and fresh member directories.
Mixed runs add `--traffic-worker "$R/worker/Fibonacci.dll"` on the same
cluster. The short controls add both the worker and `--metrics-control`.
They are separate measurements. Do not pass `--mixed`, which changes the
payload distribution. Do not compile or clean up during a measurement.

```bash
# Expanded invocation inside series.sh
caffeinate -i python3 -B .bin/run-admission-backlog.py --depth --runtime "$R/final/SlimFaas" \
  --driver "$D" --output "$R/$name" --messages 1000000 --payload-bytes 128 \
  --concurrency 32 --timeout 7200 --snapshot-mode "$mode"
```

The replay uses the completed role names. There is no need to induce
either disk stop. In the original order the first Metrics block followed
the interruption of mixed-05-E. The second followed isolated-05-E.
The original absolute path ended in `artifacts/lts-398-de-20261231`.

```bash
bash "$R/series.sh" quick-{01-A,02-B,03-C,04-D,05-E}
bash "$R/series.sh" mixed-{01-A,02-B,03-D,04-C}
bash "$R/series.sh" control-{01-A,02-B,03-D,04-C,05-E,06-E,07-C,08-D,09-B,10-A}
bash "$R/series.sh" mixed-05r-E isolated-{01-A,02-B,03-D,04-C}
bash "$R/series.sh" control-{11-A,12-B,13-D,14-C,15-E,16-E,17-C,18-D,19-B,20-A}
bash "$R/series.sh" isolated-05r-E
bash "$R/series.sh" mixed-{06-E,07-C,08-D,09-B,10-A}
bash "$R/series.sh" isolated-{06-E,07-C,08-D,09-B,10-A}
shasum -a 256 -c "$R/dependency.sha256"
shasum -a 256 -c "$R/frozen.sha256"
```

On interruption inspect `status.json`, `INCOMPLETE`, `heartbeat.json`,
`guard.jsonl`, PIDs and writer ownership. Keep all evidence, including
the original volumes. After the writers stop and several stable readings
clear the budget, invoke just the missing role with a distinct name,
for example `bash "$R/series.sh" mixed-05r2-E`. A preflight refusal with no
created files may use the same ordinal. Preserve the two-digit order and
final mode. Select exactly one complete result for each ordinal. An
interrupted sibling makes the campaign inconclusive even after a clean
retry. The script transparently compresses large closed journals using
ditto after checking their contents. The original host also used verified
long-window zstd archives of accepted.csv and receipts between blocks.
The reducers support either layout. To inspect an archived pair, extract
into an empty scratch directory and verify journal-hashes.json.

## Reduction

```bash
dotnet "$D" report --campaign "$R" --output "$R/offline.md"
python3 -B "$R/export.py" "$R" "$R/export"
python3 -B "$R/compare.py" "$R/export"
python3 -B "$R/validate.py" "$R" "$R/export"
python3 -B "$R/tails.py" "$R" "$R/export"
python3 -B .bin/prune-benchmarks.py --days 30
```

Inspect the preview before applying retention. Keep failed and pinned
evidence. The source-built report returned 756 observed rows and two gaps
on the original root. A clean replay will omit the gaps and may have
different HTTP window counts. Run the scripts from the checkout root to
reuse [the depth reader](../../2026-12-31/depth/collect.py). To compare
the published CSVs alone, copy them to a scratch directory and run
`python3 -B compare.py /path/to/copies` from this script directory.

The [per-node windows](nodes.csv) start at empty for fill and the last
release barrier for drain. [Boundary rows](phases.csv) hold process totals
at empty and restored, and deltas for subsequent observations in that
generation. The [writer export](writers.csv) uses the complete publication
log by PID. No delta spans a restart. The cycle includes hold time and
background work. The memory peak sums simultaneous RSS observations before
taking the maximum. All memory and disk columns ending in B are bytes.
[Relative changes](percent.csv) use 100 × (candidate/reference − 1).
A blank percentage with zero denominator is undefined. Reference comparisons
are descriptive numerical screens on this controller's records. The
standard HTTP comparator expects a different schema. In each pair both
candidate observations are evaluated against both reference observations.
The separate [controls](control-deltas.csv) use the same limits and keep
same-mode comparisons from each complete block.
