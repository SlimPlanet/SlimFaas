# WAL geometry and replication on ARM64

This continues [the producer and memory study](../2026-12-29/lts-ready.md) for #398 and #615.
All runtime comparisons use `4e63871b67436d5210a934504bccc9d8abf838a1` on both sides.
The campaign started at `cf743b1896be3d3c9a1d82ad3893bc351562ebe2`.
There is no change to the runtime, to the gate or to existing volumes.

## Short calibration

One ABBA block uses four new three-node clusters with the same application binary.
A uses the system page size. B pre-creates the three markers only on empty storage.
Every role has 4 KiB requests, 16 steady clients, 3 seconds of warm-up, 12 seconds per steady case,
60 paced requests and the standard burst and scaling cases. Each role starts a new supervisor and driver.
The four AB comparisons and two same-geometry comparisons reuse the roles within a block.
They are correlated. See [individual roles](platform/roles.csv), [comparisons](platform/checks.csv)
and [scaling](platform/scale.csv). Rates include the driver's recorded completion window for delivery.
Resource values cover the three runtimes including drain for asynchronous traffic.
Allocation deltas use the nearest complete three-node scrapes. The last snapshot gauge may refer to a previous phase.

On the M4 Pro (macOS arm64, 14 cores, 48 GiB, APFS, 16 KiB pages, Release Native AOT),
32 KiB failed two AB comparisons on paced traffic. The same candidate failed its own control.
64 KiB passed all four AB comparisons with 1,349 and 1,364 steady accepts/s against 1,099 and 1,127.
The control at 16 KiB in that block also failed, so repeating the faster geometry under a fixed load matters.

## Reproduction

Use an empty absolute directory in `W`. Archive the runtime SHA above with `git archive`.
Publish `src/SlimFaas` to `$W/guard` in Release for `osx-arm64` with `-p:SkipClientAppBuild=true`
and `-p:SourceRevisionId=$G`. Copy the Release net11.0 benchmark driver's build output to
`$W/official`. Point `$W/memory` at the common MemoryLab build from
`741cd725a739364c57ac3bf77b61c9d6016db595` (unused in HTTP workloads).
Use .NET SDK 11.0.101. Keep all raw evidence outside the checkout's tracked files.

```bash
G=4e63871b67436d5210a934504bccc9d8abf838a1
Q=docs/reliability/2026-12-30/platform
echo "$G" > "$W/guard.commit"
for n in 32 64; do
  python3 "$Q/matrix.py" "$W" "m$n" macos 16 "$n"
  code=0
  python3 .bin/run-platform-matrix.py --config "$W/m$n.json" --blocks http --output "$W/m$n" || code=$?
  test "$code" -le 1 && test -s "$W/m$n/matrix.json" || exit 2
  python3 -B "$Q/controls.py" "$W/m$n"
  dotnet "$W/official/SlimFaas.Benchmarks.dll" report --campaign "$W/m$n" --output "$W/m$n/publication.md"
done
python3 -B "$Q/review.py" "$W" "$W/m32" "$W/m64"
```

## Linux calibration and disk budget

The comparison uses a Fedora Podman VM (Linux 7.1.3, aarch64, 4 KiB pages, 7 CPUs,
15 GiB) on the same host. The three local replicas, function, supervisor and driver
share one 6 CPU, 8 GiB cgroup and use loopback. Storage is VM-native XFS.
This is the production Dockerfile's self-contained trimmed managed build for linux-musl-arm64.
The tools image inherits the application. The two platforms use different publish modes,
page sizes and CPU budgets. Neither an emulated AMD64 run nor a direct comparison
of absolute results between those platforms would isolate a WAL effect.
The pinned source includes DotNext.AspNetCore.Cluster 6.18.1, MemoryPack 1.22.0,
KubernetesClient.Aot 21.0.41 and prometheus-net 8.2.1.

| Artifact | SHA-256 |
| --- | --- |
| macOS native runtime | `4c3538ad03e53c238e27148bd5c50ec3a7b8cbf34b26a1bc146a0bcc00cdbada` |
| macOS stock driver | `3d39d9326a4c1cb31b477d9fefa342dc8b72cb1deccfb16e7a8667a4ab10c025` |
| Linux production image ID | `99319c5b1012fa1ba7e47bb2b8b0c56c93213a359c8039d07f8ac088160652ee` |
| Linux tools image ID | `0ecf8160a18a27a4110faae9f693fc8db5c24d033c1ae00ba68ab3dbe258317b` |
| Linux diagnostic image ID | `360299251845e2ce812aec53cfd5285d87e48cb48bd12bd793f402acf9949a30` |

At 16 clients the 32 KiB roles accepted 1,155–1,211/s against 607–690/s.
Two of eight comparisons failed on paced load. The repeated block passed all four pairs.
The original failures still count. In the 16 KiB block two comparisons failed on sync.
64 KiB passed four comparisons but the reference failed its sync control.
Only three of the eight Linux controls passed. A faster steady case alone cannot qualify a default.

The Linux journal was up to about 1 GiB per role before compression, with copies
in the VM, export and extracted directory. The first role of the automatic repeat
of `l32` was interrupted for disk pressure. Host space briefly reached 19.7 GiB during
shutdown. Its incomplete VM evidence is retained separately with suffix `-partial`.
The original four roles survived. The controller resumed using its frozen identity
and four fresh roles for attempt 2. Subsequent runs compressed large journals
between roles, verifying their SHA-256 after decompression. No partial result entered the table.
Reserve space for a second block and the raw export, on top of the 20 GiB floor.
Only reclaim unused sparse VM blocks with all writers stopped.

From an archived tree, build the production and tools images before any measurements.

```bash
RT=localhost/slimfaas-lts398:runtime-p30
TI=localhost/slimfaas-lts398:tools-p30
podman build --platform linux/arm64 --build-arg TARGETARCH=arm64 \
  --build-arg BUILDPLATFORM=linux/arm64 --build-arg TARGETPLATFORM=linux/arm64 \
  --build-arg SOURCE_REVISION_ID="$G" -f Dockerfile -t "$RT" .
podman build --platform linux/arm64 --build-arg RUNTIME_IMAGE="$RT" \
  -f benchmarks/platform/Dockerfile -t "$TI" .
podman image inspect "$TI" "$RT" --format '{{.Id}} {{.Digest}}' > "$W/image-id"
for n in 32 16 64; do
  python3 "$Q/matrix.py" "$W" "l$n" podman 4 "$n"
done
```

Run the matrix, controls and report commands above for each config, replacing `m` with `l`.
Use a unique prefix and independent VM evidence root for each replay. Resolve build hosts
in the VM when its build container cannot resolve the package feeds.

## Fixed-rate diagnostics

[The driver overlay](platform/sweep.py) schedules the same asynchronous 4 KiB requests as the previous
slot study with 256 workers and no warm-up. It stores UTC send and successful response ticks,
monotonic scheduling delay, and target counts in 100 ms UTC bins. The client journal is gzip-buffered
only here. Reuse the same host clock, connection pool and cluster for successive stages within a sweep.
Each stage drains before the next, so the order includes JIT, connections, cache and snapshot history.
The sweeps ran in ascending geometry order on macOS and descending order on Linux.

[Per-stage results](platform/rates.csv) include requested, issued, accepted and delivered rates.
[Progress](platform/progress.csv) shows cumulative counts on bin boundaries.
Outstanding means requests issued minus target arrivals at each boundary, including in-flight requests.
The response balance can be negative when the function beats the HTTP response.
The driver counts distinct IDs separately. The delivered rate includes the measured drain and
verification time, which is material for a 12 s interval. Delivery bins are independently reconciled
with the target count. The final partial bin is excluded from deadline counts.

All 56 short stages completed with no failed requests, missing IDs or duplicates.
At 1,900/s the macOS HTTP / arrival p99 values were 138 / 659 ms at 16 KiB,
27 / 62 ms at 32 KiB and 19 / 44 ms at 64 KiB. At 4,000/s with 64 KiB the
generator kept up on both platforms while outstanding work rose from about 2,469 to
12,394 on macOS and 1,230 to 8,066 on Linux. Conversely the default Linux volume
only sent 1,332/s at a requested 1,900/s and schedule delay p99 was 5.1 seconds.
A nominal target beyond the client limit is not an achieved rate.

For an isolated diagnostic build, apply the overlay once at the archived SHA, then build
the Release driver into a separate directory. For Linux also publish it for linux-musl-arm64
to `stage/sweep` with self-contained enabled and trimming and AOT disabled.
Use the normal binaries for the official matrix.

```bash
python3 -B "$Q/sweep.py" "$ARCHIVE"
dotnet build "$ARCHIVE/benchmarks/SlimFaas.Benchmarks" -c Release -p:SkipClientAppBuild=true
DRIVER="$ARCHIVE/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll"
export SLIMFAAS_SWEEP=500x12,1000x12,1400x12,1900x12,2500x12,3000x12,3500x12,4000x12
mkdir "$W/fm32"
echo "fm32 mac 32 guard $SLIMFAAS_SWEEP" > "$W/fm32/plan"
python3 .bin/run-platform-workload.py --runtime "$W/guard/SlimFaas" --benchmark "$DRIVER" \
  --memorylab "$W/memory/SlimFaas.MemoryLab.dll" --output "$W/fm32/workload" --source-commit "$G" \
  --suite http --duration 12 --warmup 0 --repetitions 1 --concurrency 256 --variant before \
  --ordinal 1 --payload-bytes 4096 --wal-chunk-bytes 32768
python3 -B "$Q/rates.py" "$W" "$W/fm32"
```

Omit the marker argument for the native size. Use a new directory and plan for each run.
