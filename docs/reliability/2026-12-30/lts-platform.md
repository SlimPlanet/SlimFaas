# WAL geometry and replication on ARM64

This continues [the producer and memory study](../2026-12-29/lts-ready.md) for [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) and [#615](https://github.com/SlimPlanet/SlimFaas/issues/615).
All runtime comparisons use `4e63871b67436d5210a934504bccc9d8abf838a1` on both sides.
The campaign started at `cf743b1896be3d3c9a1d82ad3893bc351562ebe2`.
There is no change to the runtime, to the gate or to existing volumes.

## Decision for 1.0

**Keep the page-size default and the draft open.** No geometry qualifies across the requested
workloads. 64 KiB is the fastest short latency candidate on macOS and kind. On Podman, 32 KiB is
close to 64 KiB with slightly lower CPU and allocations. Evaluate either only on empty,
disposable volumes. The native Linux 4 KiB geometry was overloaded at the comparison point.
There was no native AMD64 host. No product optimization, default, recovery protocol or threshold
changed in this study. The only retained execution change fixes fresh, marked storage initialization
in the dedicated Kubernetes benchmark launcher.

### Comparison at a requested 1,900 messages/s

Each row is one 12 s fixed-rate stage with 4 KiB requests and 256 available client workers.
Rates are messages/s. Triples are p50 / p95 / p99 in ms. Throughput includes all accepts,
including late sends. Delivery includes drain and verification. **No maximum sustainable rate
was established.** The final column below shows an observed short screening point followed
by a higher load with clear backlog growth, both in messages/s. It does not specify a capacity limit.
See [all requested metrics in one CSV](platform/decision.csv) and [the full sweep](platform/rates.csv).
The macOS half-hour 64 KiB run recovered to its initial outstanding count at 1,900/s with
large intermittent delays. The matching 16 KiB reference failed to finish.

| Platform | KiB | Sent | Accepted | Delivered | HTTP ms | Arrival ms | Peak outstanding | Screen / overload |
| --- | ---: | ---: | ---: | ---: | --- | --- | ---: | --- |
| macOS | 16 | 1900 | 1898 | 1702 | 18.3 / 96.2 / 137.9 | 73.0 / 522.6 / 659.2 | 1245 | 1400 / 2500 |
| macOS | 32 | 1900 | 1898 | 1702 | 10.4 / 19.2 / 27.0 | 25.2 / 44.6 / 62.2 | 116 | 3000 / 3500 |
| macOS | 64 | 1900 | 1899 | 1735 | 9.3 / 15.2 / 19.5 | 21.6 / 34.1 / 43.8 | 78 | 3500 / 4000 |
| Podman | 4 | 1332 | 1317 | 1019 | 181.3 / 325.0 / 396.2 | 8257.8 / 12546.2 / 13135.3 | 17027 | 500 / 1400 |
| Podman | 16 | 1900 | 1895 | 1727 | 15.1 / 47.9 / 88.4 | 38.6 / 145.4 / 273.1 | 464 | 1900 / 3000 |
| Podman | 32 | 1900 | 1898 | 1730 | 11.8 / 19.6 / 52.1 | 27.5 / 48.5 / 69.7 | 125 | 3000 / 3500 |
| Podman | 64 | 1900 | 1898 | 1712 | 10.5 / 16.4 / 51.5 | 24.0 / 39.6 / 65.3 | 99 | 3500 / 4000 |
| kind | 4 | 1244 | 1237 | 941 | 195.7 / 321.5 / 402.3 | 8624.0 / 13006.2 / 13327.9 | 16257 | — / 500 |
| kind | 16 | 1900 | 1899 | 1699 | 15.0 / 37.3 / 56.8 | 38.3 / 111.6 / 162.3 | 379 | 1900 / 3000 |
| kind | 32 | 1900 | 1898 | 1700 | 11.9 / 19.7 / 26.5 | 29.4 / 48.4 / 72.0 | 183 | 3000 / 3500 |
| kind | 64 | 1900 | 1898 | 1733 | 10.3 / 15.4 / 18.7 | 24.4 / 37.7 / 44.9 | 79 | 3500 / 4000 |

The same fixed runs supply the resource values below. RSS sums the three processes at sampled
peak and drain end. Allocation is decimal kB per accept. Snapshot is the maximum sampled
last-duration gauge in ms, where zero can mean no visible event. Measured serialization,
flush and publication times are separate in [snapshot timings](platform/snapshots.csv).
Default SSE is the median of two separate mixed-admission role p99s, in ms. Raft bytes per
accept come from separate instrumented network windows, including replies, at the same requested
rate. A dash means unavailable. A/A shows passes for this geometry only in the short calibration.
The verdict is the **official short AB matrix** against the native reference on that platform.
The reference has no AB verdict against itself. A passing AB cell cannot override unstable
controls, other failed workloads or missing recovery evidence.

| Platform | KiB | CPU ms/op | Alloc kB/op | RSS MiB peak / end | Entries/op | Raft B/op | Snapshot ms | Default SSE | A/A | Short AB |
| --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: | ---: | --- |
| macOS | 16 | 1.621 | 223.3 | 663 / 637 | 0.0463 | — | 3 | 2.41 | 1/2 | INCONCLUSIVE |
| macOS | 32 | 1.586 | 245.7 | 554 / 488 | 0.0891 | — | 4 | — | 0/1 | FAIL |
| macOS | 64 | 1.465 | 250.9 | 539 / 539 | 0.1027 | — | 0 | 2.94 | 1/1 | PASS |
| Podman | 4 | 1.071 | 231.0 | 919 / 883 | 0.0205 | 10866 | 29 | — | 1/4 | INCONCLUSIVE |
| Podman | 16 | 0.946 | 221.8 | 575 / 457 | 0.0568 | 10799 | 0 | — | 1/1 | FAIL |
| Podman | 32 | 0.961 | 230.5 | 545 / 531 | 0.0775 | 10871 | 0 | — | 0/2 | FAIL |
| Podman | 64 | 0.993 | 232.5 | 551 / 551 | 0.0906 | 10847 | 1 | — | 1/1 | PASS |
| kind | 4 | 1.08 | 232.6 | 1043 / 849 | 0.0196 | 10810 | 57 | — | 1/4 | INCONCLUSIVE |
| kind | 16 | 0.923 | 228.5 | 636 / 571 | 0.0576 | 10771 | 0 | — | 0/1 | PASS |
| kind | 32 | 0.974 | 233.3 | 632 / 518 | 0.0752 | 10798 | 0 | — | 0/2 | FAIL |
| kind | 64 | 0.993 | 238.5 | 600 / 563 | 0.0915 | 10871 | 1 | — | 0/1 | PASS |

On macOS, 16 to 32 KiB reduced arrival p99 from 659 to 62 ms and sampled peak RSS by 16%.
CPU per accept fell 2.2% while allocations rose 10.0%. Entries per accept increased 92%.
At 64 KiB the fixed-rate entry ratio against 16 KiB reached **2.22×**. This exceeds the
official 2× allowance if applied to this diagnostic. The short closed-loop gate runs at
different achieved rates. On Linux and kind the smaller 16 KiB comparison is more informative
than treating a saturated 4 KiB run as a matched baseline. At 1,900/s, 16 to 32 KiB cut arrival
p99 from 273 to 70 ms on Podman and from 162 to 72 ms on kind, with higher CPU per message.
Raft frame cost increased by less than 1% in both separate network measurements.

The last [worker slot study](../2026-12-29/lts-slots.md#what-holds-a-slot) used
`9e577094656d9953d6d559610287037b9206afd5`. The only later change in the two runtime projects
was marker validation. At 1,900/s, 16 to 32 KiB reduced push-to-reservation from 103.25
to 14.18 ms, total slot hold from 62.82 to 26.25 ms and confirmation batch start to apply
from 14.95 to 6.72 ms. Those are historical instrumented macOS medians of role means.
The new cross-platform runs measure outstanding requests, reservations and drain. They do
not track per-ID slot occupancy or time to durable confirmation across all eight rates.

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
ARCHIVE="$W/source"
mkdir "$ARCHIVE"
git archive "$G" | tar -xf - -C "$ARCHIVE"
dotnet publish "$ARCHIVE/src/SlimFaas/SlimFaas.csproj" -c Release -r osx-arm64 \
  -p:SkipClientAppBuild=true -p:SourceRevisionId="$G" -o "$W/guard"
dotnet build "$ARCHIVE/benchmarks/SlimFaas.Benchmarks" -c Release -p:SkipClientAppBuild=true
cp -R "$ARCHIVE/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0" "$W/official"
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

The comparison uses a Fedora Podman 6.1.4 VM (Linux 7.1.3, aarch64, 4 KiB pages, 7 CPUs,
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

## Endurance and a failed reference

The [six ten-minute runs](platform/endurance.csv) use new volumes. They ran first at 1,900/s
in order 16, 32, 64 KiB, then in reverse at 2,800, 2,400 and 1,500/s respectively.
The latter target approximately 80% of 3,500, 3,000 and 1,900/s from the short scan.
Those are provisional estimates. Mean rates obscure large catch-up bursts.

| macOS WAL KiB | Offered/s | Accepted/s | Delivered/s | HTTP p99 ms | Arrival p99 ms | Peak outstanding | Schedule p99 ms | Entries/op |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 16 | 1900 | 1899.9 | 1895.9 | 211.2 | 9559.9 | 23398 | 2092 | 0.0500 |
| 32 | 1900 | 1900.0 | 1887.8 | 106.1 | 4393.4 | 16207 | 3884 | 0.0833 |
| 64 | 1900 | 1900.0 | 1895.9 | 49.8 | 2471.0 | 12153 | 2686 | 0.0970 |
| 64 | 2800 | 2800.0 | 2793.1 | 71.7 | 9335.8 | 35862 | 5314 | 0.0550 |
| 32 | 2400 | 2399.9 | 2395.4 | 61.5 | 5524.6 | 21012 | 3519 | 0.0600 |
| 16 | 1500 | 1500.0 | 1496.4 | 92.1 | 3008.4 | 9247 | 1542 | 0.0900 |

All six reconciled with no failed requests, missing IDs or duplicates.
For example at 32 KiB and 1,900/s, the median outstanding count over the last five seconds was
11,077, against 46 at the first quarter. [Ten-second cumulative counts](platform/endurance-progress.csv)
retain the intervening recoveries. A successful drain after a stop is insufficient evidence of sustained service.

The half-hour order was 64 then 16 KiB, at 1,900/s. The first accepted and delivered all
3,420,000 messages, no duplicates. HTTP p99 was 36.5 ms and arrival p99 was 722.4 ms.
After a 1.83 s interval without a new send around 825 s, the generator fell up to 3.91 s behind.
Four of six scrapes around the subsequent peak of 8,462 outstanding messages observed no leader lease.
Host swap was zero and CPU busy averaged 74.8% in that window. The sum of measured GC pauses on three
nodes was 264 ms. These are associations. A lease gauge can miss changes between scrapes.
[Stall windows](platform/stalls.csv) use three seconds on each side including the entire gap.
The application HTTP and arrival clocks start at issuance, excluding schedule delay.

**The 16 KiB reference did not finish.** Its [three-replica queue samples](platform/incomplete.csv)
show transient backlogs earlier in the run, then 87 items at 1,331 seconds, 30,404 at 1,421,
91,829 at 1,512 and 498,174 at 2,008. The latest snapshot grew from 0.7 MiB to over 2.1 GiB
per replica. Observed last durations reached seconds. Total GC committed exceeded 9.8 GiB.
Here backlog persists across snapshots. Each new snapshot serializes a large live queue.
`ApplyAsync` still triggers at the existing byte or entry budget. The next apply must
finish the preceding snapshot. This is a plausible amplification mechanism under overload.
The data do not establish which stall started the sustained divergence.

At 33 minutes the driver had still not finished issuing the planned requests.
The original disk monitor logged low space but did not stop the workload automatically.
The run was stopped for storage pressure, with fewer than 13 GiB free at one check.
The output contains the failed status (driver terminated), partial journal, logs and metrics.
The complete stopped state, including in-progress snapshot files, was archived losslessly
and verified against every file hash (6,317 paths, archive SHA-256
`b1cb3fe0344369aa3bfc41e502bd895effa4c3491bda91fbc7c1707d198b02e3`).
There is no final ID reconciliation or latency verdict for this run.
Do not rerun it without a bounded disk watchdog and space for multiple live snapshot generations on all replicas.
Preserve the partial attempt. No completed 30-minute A/B comparison can be claimed.

For reproduction set `SLIMFAAS_SWEEP` to one of `1900x600`, `1500x600`, `2400x600`,
`2800x600` or `1900x1800` and use independent plans and directories as above.
The half-hour runs also used the [host sampler](../2026-12-29/account/host_usage.py)
writing to `$W/<run>-host.jsonl`. Run [stalls.py](platform/stalls.py) with an output CSV
and the completed run directories, or [failure.py](platform/failure.py) with an incomplete
directory followed by an output CSV. No request-level confidence interval is appropriate.

## Linux replication and grouping

[The flow counter](platform/flows.c) follows the earlier
[loopback probe](../2026-11-08/scripts/raft-traffic-probe.py) with per-connection and 100 ms bins.
It counts one outgoing copy per observed TCP packet, including pure ACKs. It writes no application content.
The diagnostic runtime records private HTTP operation labels and port pairs. The
[analyzer](platform/traffic.py) joins them with socket owners, retaining ambiguous, unknown and
same-process flows separately. A connection carrying both heartbeats and entries stays in Raft.
Protocol checks and producer batches stay separate. We cannot assign exact byte counts to individual
HTTP/2 streams on a multiplexed connection. See [RPC counts](platform/rpc.csv),
[flows](platform/by-flow.csv), [node totals](platform/by-node.csv), [entry distributions](platform/traffic.csv)
and [instrumented rates](platform/instrumented.csv). All four Linux runs reported zero kernel drops,
invalid records and receiver shortfalls. The retransmission delta covers the namespace, including the driver.

The table covers the complete 100 ms bins inside each 1,900/s resource window, including drain.
All 22,800 IDs were accepted and delivered once per run. Counts use one copy per applied index
with replica agreement. Frame sizes include the loopback link header. Offload and coalescing affect
packet counts. Physical network cost is unknown.

| KiB | Accepted/s | Ops/batch | Batches/entry | Items/reservation | Entries/msg | Serialized B/msg | Raft TCP B/msg | Raft frame B/msg | Producer frame B/msg | Replication p50 / p95 / p99 ms |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 4 | 1259 | 57.6 | 1.70 | 194.9 | 0.0205 | 5319 | 10651 | 10866 | 3441 | 10.1 / 112.9 / 156.4 |
| 16 | 1896 | 15.0 | 2.57 | 86.0 | 0.0522 | 5344 | 10720 | 10799 | 3952 | 6.4 / 13.9 / 24.1 |
| 32 | 1899 | 10.9 | 2.54 | 55.9 | 0.0732 | 5353 | 10801 | 10871 | 3849 | 4.2 / 7.7 / 10.2 |
| 64 | 1893 | 9.7 | 2.30 | 44.8 | 0.0907 | 5357 | 10776 | 10847 | 3568 | 3.0 / 5.0 / 7.0 |

The 4 KiB row is overloaded. At matched 500/s, 4 to 32 KiB raises entries/message
from 0.2415 to 0.3687 and Raft frame bytes/message from 11,441 to 11,622.
At 1,900/s the matched 16 to 32 KiB increase is about 40% in entries and **0.66%** in frames.
Extrapolating the latter delta gives roughly 72 kB, 7.2 MB and 72 MB extra Raft traffic for
1,000, 100,000 and one million messages respectively (decimal units).
At idle we observed 10.6–11.1 kB/s of Raft traffic. At 32 KiB the leader handled 4,229 successful
producer RPCs and the followers completed 3,331 append RPCs and 108 heartbeats in the 1,900/s window.
Replication wall time includes waiting for quorum. Whole-cluster CPU/message rose from 0.94 to
1.02 ms in this diagnostic. The counters cannot isolate CPU consumed only by replication.
These figures do not justify a new pass threshold or a conversion from entry count to physical bytes.

The [producer ledger](../2026-12-29/ready/join.py) requires a previous acknowledgement before
another drain. With 32 KiB at 1,900/s, 38,267 of 46,041 operations were queued by that acknowledgement.
3,337 of 4,233 batches were already complete, 680 held only a prefix. A producer can speculate about
encoding a prefix, but it does not know the final boundary. Concurrently sealing that prefix could
split larger batches. Median time from acknowledgement to send for ready work was 46 µs, versus
4.17 ms for replication. Replacing the intermediate object and typed arrays in
`MultiRateAdaptiveBatcher` would leave the replication count unchanged. At the observed 10.9
operations/batch, removing even two 64-bit reference slots per operation would save about
32 B/message in element storage against roughly 224 kB allocated per message. This estimate
excludes array headers, boxing and payloads.

The leader left zero requests behind. No producer hit 512 operations. Only 86 operations arrived
between drain and sealing. 832 entries already mixed operation categories and three carried
maintenance alone. Even removing those three whole entries would save under 0.2%.
A small reservation is bounded by the current queue head, free slots and the replicated admission
decision. The ledger cannot certify that more items were simultaneously eligible. A later push or
confirmation is insufficient evidence. The adaptive batching tiers react to load while the coordinator
takes compatible ready requests. With the leader queue empty at selection, using observed replication
latency to wait for future arrivals would add a new delay. Keep FIFO, producer retries, confirmation
limits and the durable HTTP 202 boundary unchanged. No producer change was selected.

## Snapshot and memory probes

[Independent samples](platform/memory.csv) report sums for three nodes in MiB, mapping costs and time
offsets. [Snapshot records](platform/snapshots.csv) time serialization, durable flush, publication
and retirement of prior snapshot files. [Matched deltas](platform/snapshot-deltas.csv) use the
nearest mapping samples to trigger and publication plus 0.5 and 2 seconds. They pool overlapping
replica events descriptively. A WAL mapping disappearing is evidence of unmapping, not proof of
the exact filesystem unlink time.

On Linux at 32 KiB the paced phase after saturation began at 1,101 MiB RSS, including
96 MiB of resident WAL and 736 MiB anonymous. It ended at 1,010 MiB with only 1 MiB of WAL and
741 MiB anonymous. GC committed stayed at 672 MiB. Over the same phase, cgroup file cache
fell from 612 to 256 MiB. It includes other processes and files. Adding it to RSS would
double count mapped pages. After the subsequent bursts and rests, 300 s of idle reduced RSS
from 925 to 559 MiB and committed GC memory from 579 to 250 MiB. At 4 KiB the corresponding
final RSS was 556 MiB. The initial peak includes a real transient mapping cost.
Anonymous and committed memory can take much longer to fall.

`smaps` separates mapped WAL, other file mappings and anonymous pages.
`/proc/status` also reports shared memory. The GC gauges represent the last collection and
include LOH and fragmentation. Committed, live and resident memory overlap. These measurements
cannot assign the remainder uniquely to native buffers, managed pools, old immutable views or indexes.
The persistent growth during the interrupted run has independent evidence of a live backlog.
No forced GC, altered snapshot trigger, discarded peak or disabled flush was used.

### Recreate the instrumented Linux runs

Apply [diagnostic.py](platform/diagnostic.py) to a fresh archive of the runtime SHA.
Publish the instrumented application to `stage/meter` with the production ARM64 .NET flags and
the diagnostic driver to `stage/sweep`. Copy `flows.c`, `local.sh`, `resident.py` and
`diag.Dockerfile` from the platform directory into `stage`. Prepare a new writable directory
in the VM for every run. Only the diagnostic container needs the raw packet capability.

```bash
podman build --platform linux/arm64 --build-arg TOOLS="$TI" -f stage/diag.Dockerfile -t localhost/study stage
export SLIMFAAS_SWEEP=idlex15,pacedx60,500x12,1900x12,pacedx60,4000x12,pacedx60,idlex15,burstx1000,burstx1000,idlex60,pacedx60,idlex300,burstx1000
podman run --rm --cpus 6 --memory 8g --user 0:0 --cap-add NET_RAW \
  -e SLIMFAAS_SWEEP -e WAL=32 -e SOURCE="$G" -v "$VM_DIR:/evidence:Z" \
  --entrypoint sh localhost/study /study/local.sh meter
```

For 4 KiB the overload stage used 2,500/s. The 16 and 64 KiB runs ended after the second
paced stage. Order was 32, 4, 16, 64. Use `guard` with UID 1000 and no extra capability for
a fixed-rate diagnostic on the production image. Export after shutdown, save the plan as
`<name> linux <KiB> <guard|meter> <comma-separated-plan>` in file `plan`, then pass an output
directory followed by run directories to `rates.py`, `traffic.py` and `memory.py`.
The last two require instrumented evidence.

## Kubernetes and controlled inter-pod delay

A dedicated kind v0.33.0 cluster running Kubernetes v1.37.0 in the same ARM64 VM ran one control plane and three workers.
Required anti-affinity placed the SlimFaas StatefulSet replicas on distinct workers.
Each had its own 2 GiB nominal hostPath PV backed by XFS and a 1 GiB memory limit.
The generator ran on the control plane with a 2 GiB limit. Functions and generator used the
cluster's DNS and Services. No port forward participated. The workers share the VM's physical
CPU, clock and disk. This simulation cannot establish multi-host durability or physical NIC cost.

**Bootstrap failure and fix.** The first matrix `k32` timed out twice before measurement on the
32 KiB roles, with term and log index zero and no leader. The default roles started.
Pre-creating a marker made the node directory non-empty. In persistent membership mode,
no pod was eligible to initialize the Raft group. The launcher now prepares a one-time permission
outside the data volumes, using the existing storage safety checks. Pod zero consumes it before
exec. The other pods never receive it. A replay cannot grant it again. The runtime binary is unchanged.
The [launcher change](https://github.com/SlimPlanet/SlimFaas/commit/6b30eecbec2d68cc6f42b8c34883cc61ffd8f473)
includes success, refusal and one-shot tests. The original inconclusive block remains in the CSV.

After the fix, `kb32` ran two complete blocks. One of eight AB pairs failed on paced load.
`k16` and `k64` passed all four pairs each. Seven of the eight same-geometry controls failed.
At 64 KiB the steady roles accepted 1,389 and 1,407/s against 708 and 710/s. All official kind
roles used `--no-http-journal` to fit the VM and host budget. Compressed latency samples, IDs
at the target, logs and process metrics remain available. No complete individual exchange
journal exists for those roles. Never pool them with journaled local runs.

The [fixed-rate sweeps](platform/rates.csv) used the same production application with a
separate driver and target. Native 4 KiB could not sustain even the first cold 500/s stage
(287 sends/s). That result was worse than the warm instrumented run. Do not assign a rate limit
from that single comparison. At 32 KiB, outstanding work rose from 1,914 to 9,116 at 3,500/s.
At 64 KiB that stage went from 315 to 221, then 4,000/s grew from 1,772 to 8,865.
These are screening results, without a long-duration guarantee.

### Network attribution

[Per-pod flow counts](platform/pod-flows.csv) count egress only, by source and destination IP.
Sum by destination for received traffic, without adding it back into the transmitted total.
[Application requests](platform/pod-rpc.csv) use the receiving pod and connection port.
The [capture ledger](platform/pod-captures.csv) shows zero kernel drops across the 24 captures.
The [traffic table](platform/pod-traffic.csv) reports namespace retransmissions over the whole run,
including application and control traffic. It also records wall time for replication, CPU separately
in [instrumented runs](platform/pod-instrumented.csv). The first diagnostic `kn32` failed a binary
identity check because the instrumented binary ran outside `/app`. The corrected runs mount it at
the original path so the fault-agent check stays enabled.

At native delay and a requested 1,900/s, 16, 32 and 64 KiB accepted about 1,897–1,899/s.
Going from 16 to 32 KiB increased leader entries from 1,089 to 1,606 but only raised frame bytes
from 10,771 to 10,798 per accepted and delivered message. The observed delta extrapolates to
27 kB, 2.7 MB or 27 MB for 1,000, 100,000 or one million messages. The 64 KiB run used
10,871 B/message. Fixed costs change with request size, independent producers, delay and retries.

| 32 KiB added delay per direction | Mean RTT ms | Accepted/s | Arrival p99 ms | Peak outstanding | Raft frame B/msg |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 0 | 0.104 | 1898 | 69 | 125 | 10798 |
| 0.5 | 1.421 | 1898 | 82 | 136 | 10797 |
| 1 | 2.593 | 1895 | 2788 | 6771 | 10742 |
| 2 | 4.737 | 1856 | 4712 | 12799 | 10704 |
| 5 | 10.961 | 1890 | 2400 | 4562 | 10688 |

Netem selected only the two peer IPs inside each owned pod's network namespace. The RTT is the mean
of three 10-ping directed paths before the load. At 2 ms per direction two duplicate producer requests
were recorded at leader apply, with zero sequence gaps. All three replicas agreed. That window is
excluded from the clean grouping analysis. Each run delivered 22,800 unique IDs with no duplicate
at the target. Delay did not produce monotonic tails in this small sample. Lower bytes/message under
load can reflect larger batches while delivery deteriorates.

### Recreate kind runs

Use the repository's [dedicated kind instructions](../../benchmarking.md#safe-storage-initialization-for-dedicated-kind-faults).
The disposable cluster name was `slimfaas-lts398-p30`. Use a private kubeconfig and the launcher's
context alias `kind-slimfaas-pr506` pointing only to that new cluster. Mount the new VM directory
`/var/home/core/slimfaas-pr506/runs` at `/evidence/runs` on all four nodes. Record name/UID pairs
in `$W/kube/node-uids.json`. Load both images with containerd on every node. Verify the config
IDs in the Linux table, then tag each imported manifest by its immutable digest. The tested
containerd manifest digests were `sha256:a7432753d26ed63801c12dacee83bc06dfa45aa542b6499acbe89ee690f17f76`
for production and `sha256:fc610177441776a7b6e326bbbab5a2600ca0b4e732d091c6611016acdcdb25d8` for tools.
Write full image references to `$W/runtime.digest` and `$W/controller.digest`.
Save the workload controller's source SHA and both manifests. On the tested cluster all 33
namespaces had shutdown proof and a log coverage manifest before cluster removal.

```bash
python3 "$Q/matrix.py" "$W" kb32 kubernetes 4 32 --no-journal
python3 .bin/run-platform-matrix.py --config "$W/kb32.json" --blocks http --output "$W/kb32"
```

Repeat with distinct names and 16 and 64 KiB. For diagnostics only, copy the published
`meter`, `sweep` and static `flows` executable to `/evidence/runs/.diag` on the VM.
Run the [kind diagnostic](platform/kind.py) with new namespaces per measurement.

```bash
python3 -B "$Q/kind.py" "$W" kf32 32 0 guard 500x12,1000x12,1400x12,1900x12,2500x12,3000x12,3500x12,4000x12
python3 -B "$Q/kind.py" "$W" kn32b 32 0 meter idlex15,500x12,1900x12
python3 -B "$Q/kind.py" "$W" kd5 32 500 meter idlex15,500x12,1900x12
python3 -B "$Q/pods.py" "$W" "$W/kn32b" "$W/kd5"
```

The delay argument is in microseconds. The additional runs used 1000, 2000 and 5000.
The VM and host must have room for the original volumes and export. The pod network disappears
with each pod. The commands never modify the worker's or VM's root network namespace.

## Admission, memory cycles and extended official profiles

The following macOS blocks compare 16 and 64 KiB with independent volumes, using the
stock driver without the optional per-request journal. Signals include steady HTTP,
4 KiB paced requests and the 1,000-request 4 KiB burst even in the large steady case.
A comparison can fail multiple checks. See [checks](platform/checks.csv) for each reason.

| Campaign | Steady payload | Clients | Seconds | AB passed | A/A passed | Matrix |
| --- | --- | --- | ---: | ---: | ---: | --- |
| long64 | 4 KiB | 16 | 60 | 4/4 | 2/2 | PASS |
| wide64 | 4 KiB | 1, 32, 64, 128 | 12 | 0/4 | 0/2 | FAIL |
| large64 | 2 MiB | 1, 16 | 12 | 1/8 | 0/4 | FAIL |

The long profile uses five seconds of warm-up and 600 paced messages. High concurrency
failed on async steady and burst tails. The 2 MiB runs failed on steady cases even at one
client. The three campaigns recorded 308,638, 438,594 and 24,271 distinct async deliveries
respectively, zero missing and zero duplicates within each case. All 16 scaling runs accepted
200/200, reached four ready workers and drained before timeout. The scaling messages are separate.

Earlier attempts `big64` (2 MiB) and `many64` (four concurrencies) were inconclusive.
A 23 GiB free-space cutoff interrupted five and four roles respectively. Three complete roles
in `big64` remain in the data. For the fresh `large64` replay, completed spilled payloads were
transparently compressed on APFS between roles (`ditto --hfsCompression`) only after writer
shutdown, file-by-file SHA-256 verification and a check for smaller physical storage.
Reserve space for every role's three copies of spilled files on top of active WAL and snapshot
generations. No payload compression took place in the measured request path.

[Admission runs](platform/admission.csv) used three local gateways and three real Fibonacci workers,
32 balanced clients, equal counts of GET, SSE, chat and async requests, and a 50 ms stream delay.
Each mode used one ABBA block, with 60,000 requests per Local role and 12,000 per other role.
Metrics uses Local sync admission and async metrics. The driver reports a combined streaming p99.
The table separates the SSE endpoint, showing the two role p99s per geometry in milliseconds.

| Mode | 16 KiB SSE | 64 KiB SSE |
| --- | --- | --- |
| Default | 2.34, 2.48 | 3.07, 2.80 |
| Local | 86.75, 123.17 | 149.37, 197.31 |
| Strict | 857.25, 873.30 | 883.66, 834.90 |
| Metrics | 105.36, 105.21 | 200.40, 202.40 |

All 384,000 requests succeeded. Each of the 96,000 async receipts matched the ID, queue ID and
payload SHA-256 with one start and one completion. Jain's index across the three async destinations
exceeded 0.9995 in every role. The counts in the CSV are sorted by share. They do not measure
the split for sync traffic. The Metrics and Local TTFB results are adverse even with fair async delivery.

[Thirty cycles](platform/cycles.csv) filled the same three-node 64 KiB cluster to 1,000, 5,500
and 10,000 queue items ten times in succession with Strict admission, 32 clients and 128-byte
payloads. All three replicas reached each depth and returned to zero with unchanged process starts.
All 165,000 deliveries matched their receipts. Median drain times by depth were 4.99, 10.01 and
15.13 seconds. After 60 seconds of cooldown, median RSS was 550, 547 and 565 MiB respectively.
The initial pre-load idle ended at 348 MiB. Cycle three ended at 524 MiB, cycle 30 at 563 MiB.
There is warm-up growth and a higher empty-queue footprint. Thirty cycles cannot exclude a slow leak.

Recreate the matrix configs with [matrix.py](platform/matrix.py), then use the same commands as
in short calibration. Run the independent fixtures from the repository root. The worker is the
framework-dependent Release publish of `samples/Fibonacci` at `9e577094656d9953d6d559610287037b9206afd5`
with AOT and trimming disabled (DLL SHA-256 `430ad2ba6420e999a880c9bb6bae8e69e817dad6520c6a680cd29b7b52c205fe`).
The [fixture generator](platform/fixtures.py) reuses the 28 December launchers. Keep the two
reference files identical to the runtime source string.

```bash
python3 "$Q/matrix.py" "$W" long64 macos 16 64 --duration 60 --paced 600 --no-journal
python3 "$Q/matrix.py" "$W" wide64 macos 16 64 --clients 1,32,64,128 --no-journal
python3 "$Q/matrix.py" "$W" large64 macos 16 64 --sizes 2097152 --clients 1,16 --no-journal
export R="$W" D="$W/official/SlimFaas.Benchmarks.dll" RUNTIME="$W/guard/SlimFaas"
cp "$W/guard.commit" "$W/ref.commit"
cp "$W/guard.commit" "$W/final.commit"
python3 -B "$Q/fixtures.py" "$W" --candidate 64
python3 -B "$W/admit.py" admit64 Default Local Strict Metrics
python3 -B "$W/depths.py" depths64
python3 -B "$Q/deliveries.py" "$W" "$W"
```

## macOS memory by workload history

The instrumented macOS runs were ordered 32, 16, 64 KiB. They use the same staged driver and
probe overlay as Linux with Native AOT. The [resident sampler](platform/resident.py) requested
RSS every 125 ms and `vmmap -wide -pages` every ten seconds in a separate thread. Mapping samples
span three processes sequentially. See the [time offsets](platform/memory.csv) before associating
a value with a particular instant. Scanning mappings can disturb scheduling. Five of the 24
non-idle macOS stages lack at least one per-index replica apply record in the diagnostic log.
[The ledger](platform/mac-batches.csv) omits grouping conclusions for those stages. This gap
limits attribution even though the independent [delivery counts](platform/instrumented.csv) reconcile.

| 60 paced requests after | WAL KiB | Start / peak / 6 s / end RSS MiB | Peak time s | Start / end GC committed MiB | Nearest start / end WAL MiB |
| --- | ---: | --- | ---: | --- | --- |
| Startup and 15 s idle | 16 | 349 / 366 / 362 / 366 | 8.52 | 87 / 89 | 1.2 / 1.2 |
| Startup and 15 s idle | 32 | 346 / 380 / 375 / 380 | 8.54 | 75 / 98 | 0.6 / 0.6 |
| Startup and 15 s idle | 64 | 338 / 375 / 367 / 375 | 8.59 | 77 / 85 | 0.3 / 0.3 |
| 500 then 1,900/s | 16 | 696 / 698 / 697 / 697 | 5.22 | 354 / 355 | 70.8 / 72.0 |
| 500 then 1,900/s | 32 | 581 / 583 / 583 / 582 | 6.92 | 297 / 297 | 16.0 / 16.5 |
| 500 then 1,900/s | 64 | 613 / 620 / 618 / 620 | 7.66 | 301 / 301 | 50.5 / 50.5 |
| 4,000/s offered | 16 | 1392 / 1393 / 1364 / 1364 | 5.59 | 1077 / 1077 | 28.4 / 0.4 |
| 4,000/s offered | 32 | 1387 / 1387 / 1317 / 1317 | 0.63 | 1031 / 1031 | 70.4 / 0.5 |

The 32 KiB post-overload peak preceded three snapshot publications. The last publication was
about 6.6 s before the end of that paced interval. Applied bytes since snapshot fell from
73.2 to 0.5 MiB. The mapping samples bracketed the change but were 4.6 and 2.8 seconds earlier
than the corresponding RSS observations. At 16 KiB the last publication was only 2.4 s before
the end. No subsecond mapping deltas are inferred from `vmmap`. Across 48 complete replica
snapshot cycles at 32 KiB the median RSS change 0.5 s after publication was −41 MiB and
after two seconds it was +13 MiB. Other requests and overlapping snapshots continued.

A 15 s rest left 1,317 MiB resident at 32 KiB. Two more bursts followed by 60 s idle left
1,239 MiB. After another paced phase and 300 s idle, RSS fell from 1,237 to 839 MiB,
with GC committed down from 921 to 558 MiB. At 16 KiB the corresponding RSS fell from
1,289 to 750 MiB. These are successive windows with different histories. They support both
a transient WAL effect on early peaks and a slower release of committed memory. They cannot
assign a leak to the earlier producer experiment or identify which individual pools retain memory.

For reproduction publish the overlay to `$W/meter` and the sweep driver to `$W/sweep`.
Use the full Linux 32 KiB plan for `nm32` and `nm16`. End `nm64` after the second paced stage.
Create a plan as for `fm32` with `meter` replacing `guard`. Run the fixed-rate workload command
with the instrumented runtime, prefixed by the following sampler invocation.

```bash
export SLIMFAAS_PROBES="$W/nm32/probes"
mkdir "$SLIMFAAS_PROBES"
python3 -B "$Q/resident.py" "$W/nm32" "$W/meter/SlimFaas" \
  python3 .bin/run-platform-workload.py --runtime "$W/meter/SlimFaas" \
  --benchmark "$W/sweep/SlimFaas.Benchmarks.dll" --memorylab "$W/memory/SlimFaas.MemoryLab.dll" \
  --output "$W/nm32/workload" --source-commit "$G" --suite http --duration 12 --warmup 0 \
  --repetitions 1 --concurrency 256 --variant before --ordinal 1 --payload-bytes 4096 --wal-chunk-bytes 32768
python3 -B "$Q/memory.py" "$W" "$W"/{n4,n16,n32,n64,nm16,nm32,nm64}
python3 -B "$Q/traffic.py" "$W" "$W"/{nm16,nm32,nm64}
```

## Synchronous gateway time

Keep the official sync comparisons. The difference between direct and sync p99 describes
two separate request populations. The [diagnostic overlay](platform/gateway.py) times a
single successful `/function` request at middleware entry, immediately before dispatch,
at the return of `SendAsync(ResponseHeadersRead)` and at middleware completion. For each
request it adds the first and last intervals before computing percentiles. This measures
in-process time outside the outbound wait. It includes admission and downstream response
handling. It omits HTTP parsing before this middleware, the final socket write and outgoing
transport work inside `SendAsync`. It is not a full client-side proxy penalty.

Two fresh 16 KiB native runs reversed concurrency order. In [g3 and g4](platform/gateway.csv),
all 222,462 spans matched the driver counts in their measured UTC windows. With one client,
the outside interval had p50 17.5 µs and p99 31.4–32.4 µs. With 16, p50 was 19.8–20.1 µs
and p99 78.5–83.5 µs. The concurrent outbound wait alone had p99 1.50–1.51 ms.
These are same-host 4 KiB echo requests. The overlay and its logging can change timing.

The first version flushed on activity. Three of the four windows in g1 and g2 had incomplete
coverage at shutdown. The CSV retains their counts and leaves their percentiles empty.
Version two flushes the diagnostic writer periodically even when idle. These are separate
Native AOT builds at the same product SHA with SHA-256 `caf117d2cdb6ec866e2291f0946ed8d10159d0683c1a7d10dd3a5d36d7327781`
and `87fe9d88edc76cc51e49badf27b398bebc7bce8721fb3711f1e01bf0fd09a3b4`.
The probe does not alter WAL flushing.

```bash
python3 -B "$Q/gateway.py" --install "$ARCHIVE"
dotnet publish "$ARCHIVE/src/SlimFaas/SlimFaas.csproj" -c Release -r osx-arm64 \
  -p:SkipClientAppBuild=true -p:SourceRevisionId="$G" -o "$W/timer2"
for run in g3 g4; do
  clients=1,16
  if [ "$run" = g4 ]; then clients=16,1; fi
  export SLIMFAAS_PROBES="$W/$run/probes"
  mkdir -p "$SLIMFAAS_PROBES"
  python3 .bin/run-platform-workload.py --runtime "$W/timer2/SlimFaas" \
    --output "$W/$run/workload" --source-commit "$G" --benchmark "$W/official/SlimFaas.Benchmarks.dll" \
    --memorylab "$W/memory/SlimFaas.MemoryLab.dll" --suite http --duration 12 --warmup 3 \
    --repetitions 1 --concurrency "$clients" --variant before --ordinal 1 \
    --payload-bytes 4096 --no-http-journal --async-paced-messages 60
done
python3 -B "$Q/gateway.py" --output "$W/gateway.csv" "$W/g3" "$W/g4"
```

For g1 and g2, install with `--buffered` on another clean archive.

## Repeatability and decision boundaries

The following macOS blocks hold steady concurrency at 16 and payload at 4 KiB.
The last three new blocks ran in order `dry64`, `long32`, `journal64`. All six
used new processes and volumes. The long profile changes duration, warm-up and paced
count together. Journal here refers to the optional driver trace, unrelated to WAL durability.
Columns show the two role rates in execution order and the actual same-size verdicts.

| Block | Warm / steady seconds | Journal | 16 KiB accepts/s | Candidate accepts/s | AB passed | 16 KiB A/A | Candidate A/A |
| --- | --- | --- | --- | --- | ---: | --- | --- |
| m32 | 3 / 12 | yes | 1141, 1115 | 1260, 1233 | 2/4 | PASS | FAIL |
| long32 | 5 / 60 | no | 1173, 1171 | 1291, 1289 | 4/4 | FAIL | PASS |
| m64 | 3 / 12 | yes | 1099, 1127 | 1349, 1364 | 4/4 | FAIL | PASS |
| dry64 | 3 / 12 | no | 1176, 1173 | 1345, 1339 | 4/4 | PASS | FAIL |
| long64 | 5 / 60 | no | 1170, 1176 | 1348, 1343 | 4/4 | PASS | PASS |
| journal64 | 5 / 60 | yes | 1155, 1152 | 1366, 1354 | 4/4 | FAIL | FAIL |

Only `long64` passed both controls. In `journal64` the reference steady rates were within
0.3%, but burst arrival p99 moved from 120.5 to 165.1 ms. Candidate burst arrival moved
from 110.1 to 126.6 ms. The `long64` candidate burst improved from 138.8 to 77.7 ms.
A directional non-regression check can pass a large improvement on identical builds.
These controls expose variability in both directions. Removing journaling alone did not
eliminate the failures. A single block per matched setting cannot assign a causal effect to it.

[Per-role sync data](platform/sync.csv) preserve raw and direct-adjusted percentiles and rate ratios.
In `l16` the first reference and candidate raw p95s were 1.304 and 1.457 ms. Direct p95s were
0.576 and 0.637 ms. Their respective differences were 0.728 and 0.820 ms, an increase of
about 13%, while the raw sync p99 stayed near 42 ms. The [dispersion table](platform/dispersion.csv)
uses min, median and max of complete roles per campaign, case and geometry. Roles reuse a
host. Several comparisons share one role, automatic repeats depend on the first result and
messages can share a Raft entry. There are at most two ABBA attempts for one exact config.
There are too few independent blocks for an informative 95% interval. Request counts cannot
supply the missing independent samples.

Across the short steady async calibrations, the sampled leader occupied each of the three
positions on macOS and Linux. It was always index zero on kind. No intra-stage lease change
was sampled. Runtime HTTP connections at the final scrape ranged from 49–54, 49–60 and 48–58
respectively. The highest sampled thread-pool backlog was 1, 42 and 14. Aggregate GC pauses
ranged from 245–287, 179–361 and 221–420 ms. Delay tier changes ranged from zero to three.
The scrapes cannot distinguish TCP congestion from scheduling delays or resolve every flush.
After the same steady shape, `m64` candidate paced starts had almost no WAL since snapshot.
In `dry64` they had 50–56 MiB. Use the same load history, separate cold and warm runs, reverse
the order in an independently planned second block and require stable controls before interpreting
small improvements. Keep all original peaks, failures and official thresholds.

[Network aggregates](platform/network.csv) show traffic per accept, per delivery, per second and
per observed packet. The 100 ms peak is scaled to B/s. The reported RPCs count server completions
by operation, including status details in the linked RPC tables. At 32 KiB and 1,900/s the
Linux Raft average was 18.50 MB/s with a 23.88 MB/s peak. The kind average was 18.79 MB/s with a
23.19 MB/s peak. No snapshot transfer or election RPC was identified in these windows. Local
snapshot writes continue independently. Preserve the 2× entry guardrail. Track frame bytes,
retransmissions, replication latency and generator lag alongside it.

Across all 73 completed official roles, scaling reached four ready workers, each run accepted
200/200 and none timed out. The completed steady, paced and burst cases recorded 2,003,330
target deliveries with zero reported misses or duplicates. Incomplete runs are excluded from
that total and remain visible in the checks. No new runtime or geometry was nominated for
integration. The conditional crash, quorum and storage migration qualification was therefore
not repeated. Prior [recovery evidence](../2026-12-28/lts-final.md) is scoped to its original
builds and cannot qualify a new default. The 30-minute reference, repeatability, 2 MiB and
high-concurrency failures are blockers for release. Keep both issues open.

### Evidence and replay

The retained local root is `artifacts/lts-398-platform-20261230` with a retention pin.
The platform controller was unchanged from `cf743b1896be3d3c9a1d82ad3893bc351562ebe2`
through the initial `k32` attempt. The corrected controller is
`6b30eecbec2d68cc6f42b8c34883cc61ffd8f473`. Each official directory has its own identity,
role logs, status and offline report. The campaign heartbeat and per-role indexes are outside
version control. Do not reuse the original volumes. Resume only an incomplete block with its
matching frozen controller, config and identity using `--resume`. Completed matrices require
a new output name. Older completed LTS request journals were archived as verified lossless
`.jsonl.zst` files. Decompress to a separate analysis directory and check the original digest
before replay. Earlier `confirm32` spilled files were transparently compressed with their
original SHA-256 verified. None of these archival steps changed WAL markers.

| Diagnostic artifact | SHA-256 |
| --- | --- |
| macOS sweep DLL | `e357c0696dfbedfe2ae7ccc10f651d8e1ab473d09fdee661711d941afd0ad71b` |
| macOS meter | `268850e12b7dfffca4e4e6a0e08e328bcf0a39d3d7600e13b845c8eb0983b784` |
| Linux sweep DLL | `b09aecfdd755ca9c14762553470100b296a986d9d9ec514a90129b17fe3a2e78` |
| Linux meter | `fd818d2c63b6e1f64c68d0c86948112866c1fe71aca6ed0a509a1f39ea08a19c` |
| Linux flow counter | `92d90bb9d4b9e23d437cc190575fc41263ea589b1b0a669e39038893ab00974c` |

Run from the root with a fresh output directory. Rebuild the summary from the committed CSVs
without needing raw journals. For new matrix inputs run `controls.py` on each completed matrix
before `review.py`. The name suffix in the table identifies the candidate geometry.

```bash
python3 -B "$Q/matrix.py" "$W" dry64 macos 16 64 --no-journal
python3 -B "$Q/matrix.py" "$W" long32 macos 16 32 --duration 60 --paced 600 --no-journal
python3 -B "$Q/matrix.py" "$W" journal64 macos 16 64 --duration 60 --paced 600
mkdir "$W/summary"
python3 -B "$Q/summary.py" "$Q" "$W/summary"
python3 -B -m unittest discover -s "$Q"
python3 -B .bin/test-platform-validation.py
python3 -B .bin/test-kubernetes-storage.py
python3 -B .bin/test-sonar-benchmark-boundary.py
python3 -B .bin/check-sonar-benchmark-boundary.py
dotnet test -c Release -p:SkipClientAppBuild=true
```

After all the matching matrices and controls exist in the evidence directory, rebuild the
role, comparison and scaling tables together. The original inconclusive attempts below
are optional inputs for a new campaign. Never trigger a disk stop to recreate one.

```bash
python3 -B "$Q/review.py" "$W/summary" \
  "$W"/{m32,m64,l32,l16,l64,k32,kb32,k16,k64,long64,big64,many64,wide64,large64,dry64,long32,journal64}
```

Local verification passed 3,117 .NET tests, 63 platform tests, seven Kubernetes storage tests,
ten benchmark boundary tests, eight diagnostic tests and the Sonar boundary check.
The site passed 17 tests and exported 24 pages. Next.js warned about 133 kB of data on
`/benchmarking` against a 128 kB guideline. All 96 recomputed sync comparisons against
the direct path matched the official role summaries within rounding precision.
