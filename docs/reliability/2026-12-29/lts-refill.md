# SlimFaas 1.0 LTS worker reservations and WAL sizing, 29 December 2026

**Release gate FAIL. Keep [#643](https://github.com/SlimPlanet/SlimFaas/pull/643) in draft.** Keep the current worker and WAL defaults. Reserving more work after the first 128 durable confirmations helps steady delivery in some runs. It also incurs burst failures. At a fixed request rate, 32 KiB chunks improve latency substantially, but paced CPU and Raft entries per accepted message exceed the limits.

The one retained runtime change, [4e63871b](https://github.com/SlimPlanet/SlimFaas/commit/4e63871b67436d5210a934504bccc9d8abf838a1), rejects incompatible WAL markers at startup. It leaves valid sizes, unmarked volumes, snapshot policy and durability unchanged. This follows the [worker confirmation study](lts-slots.md) and [earlier WAL trials](lts-tails.md) for [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) and [#615](https://github.com/SlimPlanet/SlimFaas/issues/615).

## What the worker can safely reuse

The previous study found that the worker could hold all 256 slots while waiting for responses to commit. Both experiments allow the ordinary leader to refill only confirmed slots. Outstanding owners still count against capacity. Shutdown drains outstanding work.

- **Y** [returns after the first group](refill/yield.diff) and signals the worker to resume. Delaying submission of the remaining confirmations raised median arrival p99 from 188 to 703 ms at 16 KiB and from 175 to 766 ms at 32 KiB, despite less than 1% movement in accepted requests/s. All 16 steady comparisons failed. Removed.
- **O** [submits the next group first](refill/overlap.diff). The same reader collects the pending task and releases ownership after confirmation. At unchanged WAL sizes the 64-client steady arrival p99 fell 35.8% and 42.7%, but all eight initial burst comparisons failed. Removed.

Both patches include gateway tests that start with 256 reservations, hold the first group, exercise a failed confirmation and retry, and check ownership through refill. The second version also checks that the remaining group has already been submitted while fresh work starts. Both new cases failed before each corresponding change. All 129 gateway tests passed on each experimental build. No experiment added a production setting.

## All twelve campaigns

D is the previous runtime, G adds marker validation. The suffix is the chunk size in KiB. All campaigns returned **FAIL** under `compare --criteria non-regression`. The three percentage columns show changes in median steady HTTP p99, steady arrival p99 and paced CPU/op. A positive change in those columns is worse.

Failures count synchronous, steady async, burst, paced and resource checks in that order. Resource checks include burst and paced resources, so counts can overlap. Pairs compare A1 and A4 with B2 and B3 within each block. Controls compare A1 with A4 and B2 with B3. The last column counts **failed** controls.

| Campaign | Builds | Steady accepted/s | HTTP p99 | Arrival p99 | Paced CPU/op | Failed checks | Pairs passed | Controls failed |
| --- | --- | ---: | ---: | ---: | ---: | --- | ---: | ---: |
| yield16 | D16 → Y16 | 2069 → 2056 | +3.7% | +273.7% | +0.1% | 0 / 8 / 4 / 0 / 0 | 0/8 | 3/4 |
| yield32 | D32 → Y32 | 3154 → 3137 | -0.7% | +338.3% | +2.9% | 0 / 8 / 5 / 3 / 5 | 0/8 | 3/4 |
| overlap16 | D16 → O16 | 2097 → 2122 | -14.7% | -35.8% | -1.3% | 0 / 0 / 4 / 0 / 0 | 0/4 | 2/2 |
| overlap32 | D32 → O32 | 3115 → 3125 | +1.3% | -42.7% | -0.6% | 0 / 0 / 4 / 0 / 0 | 0/4 | 2/2 |
| combined | D16 → O32 | 2089 → 3215 | -43.1% | -56.1% | -2.3% | 1 / 0 / 6 / 0 / 0 | 2/8 | 3/4 |
| burst16 | D16 → O16 | 2121 → 2033 | +26.4% | -30.1% | +1.3% | 5 / 5 / 1 / 0 / 1 | 1/8 | 3/4 |
| burstBoth | D16 → O32 | 2110 → 3105 | -30.4% | -50.4% | -2.8% | 3 / 0 / 0 / 0 / 2 | 3/8 | 4/4 |
| fixedBoth | D16 → O32 | 1897 → 1898 | -63.2% | -83.3% | +36.9% | 2 / 0 / 0 / 4 / 4 | 0/4 | 1/2 |
| repeatBoth | D16 → O32 | 1898 → 1897 | -63.8% | -76.4% | +30.5% | 0 / 0 / 0 / 7 / 7 | 1/8 | 3/4 |
| fixed16 | D16 → O16 | 1898 → 1898 | +12.2% | -0.9% | -3.4% | 1 / 5 / 1 / 1 / 0 | 2/8 | 3/4 |
| walOnly | O16 → O32 | 1898 → 1898 | -68.0% | -81.4% | +22.2% | 0 / 0 / 0 / 6 / 6 | 1/8 | 4/4 |
| guard64 | D16 → G16 | 2172 → 2128 | +13.4% | +4.9% | +1.3% | 0 / 4 / 0 / 0 / 0 | 0/4 | 2/2 |

### Separating the effects

At 64 clients, `combined` accepted **53.90%** more requests/s with 19.27% less CPU/op and 3.20% more peak RSS. Burst HTTP p95 rose from 47.95 to 59.53 ms (+24.15%) and drain increased 70.65%. Repeating bursts six times per role in `burstBoth` produced eight passing burst comparisons. Two steady peak RSS comparisons then rose 12.57% and 13.22%. The one-second steady samples in the repeated profile are diagnostic only.

At 1,900/s, `fixed16` isolates the worker. Arrival p99 moved less than 1%, HTTP p99 increased 12.2% and five steady comparisons failed. In `walOnly` **both sides run O**. Changing only the fresh WAL to 32 KiB lowered steady arrival p99 from 339.65 to 63.31 ms and CPU/op by 7.14%. Allocations rose 8.88% and Raft entries per accepted operation rose 86.69%. Two ratios exceeded 2×, peaking at 2.05×. Paced CPU rose from 34.14 to 41.71 ms/op (+22.17%). Five of eight paced CPU comparisons exceeded 20%. The independent `repeatBoth` comparison against D failed paced CPU seven times. Neither run supports a new default.

The [synchronous comparison](refill/normalization.csv) uses the gateway percentile minus the direct percentile from a separate window. In `combined` block 1 A1/B3, raw gateway p99 rose 3.71% while direct p99 fell 8.52%. Normalized p99 rose 12.68%. This failure counts.

`fixedBoth` is **inconclusive for attribution**. Free space fell from 25.43 to 19.65 GiB. The controller stopped at the phase boundary after A1, B2 and B3 completed. We verified their original digests, reclaimed space from inactive build artifacts and used `--resume` for A4 after free space stabilized above 28 GiB. The 216 s gap before A4 is in the timestamps. The completed matrix failed. We retained the partial publication and ran `repeatBoth` separately from scratch.

### Retained build and prior qualification

The [historical long profile](../2026-12-28/lts-final.md#long-profile) compares A (aligned historical), B (before worker), C (after worker) and D (optimized). Its [streaming TTFB](../2026-12-28/lts-final.md#http-admission) belongs to the admission profile. This follow-up measured enqueue response and delivery. It supplies no new TTFB measurement, long run, Linux or Kubernetes qualification.

| Steady, 4 KiB, 64 clients | D16 | G16 | Change |
| --- | ---: | ---: | ---: |
| Accepted/s | 2,171.91 | 2,127.54 | -2.04% |
| HTTP p50 ms | 26.94 | 27.29 | +1.30% |
| HTTP p95 ms | 45.81 | 46.91 | +2.40% |
| HTTP p99 ms | 62.91 | 71.36 | +13.43% |
| Arrival p99 ms | 205.07 | 215.11 | +4.90% |
| CPU ms/accepted | 1.534 | 1.538 | +0.27% |
| Peak RSS MiB | 654.66 | 667.77 | +2.00% |
| Allocated B/accepted | 221,192 | 220,722 | -0.21% |
| Raft entries/accepted | 0.03378 | 0.03394 | +0.50% |
| Sampled local wait ms | 8.00 | 9.37 | +17.0% |
| Sampled leader wait ms | 1.80 | 3.01 | +67.4% |
| Drain s | 1.303 | 1.420 | +8.96% |

`guard64` compares the retained validation change on the default 16 KiB geometry. All four HTTP p99 comparisons failed (+11.73% to +15.14%). Sync, burst, paced and resource comparisons passed. Both same-binary controls failed, including a steady failure on D. D arrival p99 varied from 176 to 234 ms. The changed validation runs only when a marker is present, and these volumes were unmarked. The gate failed, but the evidence cannot establish a runtime cost from the new check. The name refers to clients, not chunk size.

## WAL correctness and restart

DotNext.Net.Cluster 6.18.1 accepts 4 KiB alignment in its options. The WAL page index uses a shift and offsets use a mask derived from the chunk size. Those operations require powers of two. With 24 KiB, a byte at 8 KiB can already map to the wrong page. A small isolated replay passed with this size. A larger replicated write exposed the problem.

We tested 24 KiB outside the timing matrix on empty disposable volumes. A first O smoke returned 404. On a restarted copy, the gateway and port 30021 agreed on a 99,527-byte value. The original input hash was unavailable on that attempt. On a fresh **unmodified D** cluster we recorded the input hash, posted the value to `/data/sets/refill-check`, submitted one async invocation and read every reachable copy back. The gateway and 30021 matched the input. Port 30022 still returned 404 after 15 seconds **before restart**, as it did on the earlier copy. The test stopped there, leaving 30023 unobserved on both failing attempts. This establishes a read inconsistency. It does not establish permanent loss.

[Readback observations](refill/readback.csv) show the final response for each visited port, cumulative time since each check began and the number of 404s. Cycle 1 follows a complete restart. D and G at 16 and 32 KiB matched the input through the gateway and all three replicas on both cycles. G rejected a copy of the failing D volumes with `InvalidDataException` on all three nodes before readiness. We stopped the supervisor after observing the errors. Its exit code was zero. All [24 WAL files](refill/rejection.csv) retained identical SHA-256 hashes.

**Never edit or delete the marker on an existing WAL.** Keep an incompatible volume intact for recovery. The [startup check](../../../src/SlimData/WalChunkSize.cs) validates the marker before opening the log. Unmarked existing WALs retain the system page size. New Windows volumes retain 64 KiB, other new volumes retain the system page size (16 KiB here). Snapshots still use 500 entries or 32 MiB. No migration, flush change or dependency update was introduced.

## Integrity, recovery and measurement limits

- **PASS** for measured delivery. The [800 workload rows](refill/http.csv) include 1,975,530 steady, 160,000 burst and 18,240 paced pushes. All 2,153,770 were accepted and delivered with zero recorded failures, missing messages or duplicates. [Scale checks and result digests](refill/checks.csv) cover 80 separate runs of 200 messages. They reached one replica in 2.07–5.20 s, four in 4.15–8.33 s and drained in 18.09–21.23 s. Across 32,761,644 HTTP intents there were 23 unknown outcomes and two cancellations before transport, [all metrics GETs](refill/unknown.csv).
- **PASS** for [26 local recovery checks](refill/recovery.csv) on G. These cover payloads through 4 MiB, API, files, wake, retries, jobs, follower, leader and quorum suspensions for 1, 5 and 10 s, and persistent restart. Full recovery after suspension took 0.73–3.95 s. The harness recorded 290 accepted and 13 unknown operations, with no missing IDs reported. Among 88 completed delivery attempts, five failed and 83 succeeded. Two IDs had repeated attempts and no ID/function pair had repeated successes. These counts have different scopes. This test does not guarantee exactly-once delivery.
- **PASS** for 3,117 .NET tests including 19 [WAL cases](../../../tests/SlimData.Tests/WalChunkSizeTests.cs), 61 platform validation tests and 10 benchmark boundary tests. The previously accepted 12, 24 and 48 KiB cases failed the new rejection tests before the fix. Replay tests append 180,000 bytes and another committed value then reopen at 4, 8, 16, 32 and 64 KiB and with legacy state. Native publishing still reports IL2104 for MemoryPack.Core and System.Configuration.ConfigurationManager and IL3053 for MemoryPack.Core.
- [Monitoring windows](refill/windows.csv) show no sampled swap, thermal warning, missing lease or leadership change. Memory pressure reached level 2. Missing per-process samples remain blank where the host sampler could not match the same processes at both ends, including the linked D binary. CPU/op comes from the workload's process counters. Disk samples are host-wide. Queue waits sample the latest batch, not individual messages.
- [Fixed-rate schedules](refill/schedule.csv) cover 28 roles with 22,800 measured sends each. Dispatch averaged 1,899.64–1,900.15/s per role. One-second interior counts ranged from 1,811 to 1,989, and p99 schedule lateness ranged from 1.84 to 26.93 ms. Comparable mean rates can hide short stalls.
- **33/40 same-binary controls failed** at least one check. Treat magnitudes from short profiles with caution. [Medians](refill/medians.csv) pool each campaign's role and repetition values separately by side. [Official comparisons](refill/comparisons.csv) use each role's own medians and keep every threshold, including 10% throughput and latency, 20% CPU, 10% peak RSS and 2× Raft entries. No [control failure](refill/controls.csv) cancels a failed comparison.

## Reproduction

The [build manifest](refill/builds.csv) contains source, executable, driver, matrix and original file index SHA-256 identities. D is `9e577094656d9953d6d559610287037b9206afd5`. Y and O apply the named diff to D in separate archives. G is `4e63871b67436d5210a934504bccc9d8abf838a1`. The [common tools](../2026-12-28/final/tools.csv) include the identical controller, workload runner and plain driver. Both drivers use `741cd725a739364c57ac3bf77b61c9d6016db595`. Only the fixed driver uses the [scheduling overlay](slots/driver.py). All builds used Release Native AOT, SDK 11.0.101, macOS ARM64, LocalTcpGateway and three nodes on fresh volumes. The matrix runs A-B-B-A sequentially and repeats a contradictory block once.

| Profile | Campaigns | Duration / warmup / repetitions | Concurrency | Paced messages |
| --- | --- | --- | ---: | ---: |
| Closed | yield16, yield32, overlap16, overlap32, combined, guard64 | 12 s / 3 s / 1 | 64 | 300 |
| Repeated | burst16, burstBoth | 1 s / 1 s / 6 | 64 | 60 |
| Fixed | fixedBoth, repeatBoth, fixed16, walOnly | 12 s / 3 s / 1 | 256 maximum at 1,900/s steady | 60 |

All profiles used 4,096-byte payloads and 1,000-message bursts at concurrency 64. Use the [reproduction script](refill/reproduce.sh) from the root with a fresh absolute directory, enough room for four native builds, the journals and the [disk reserve](../../benchmarking.md#benchmark-and-evidence-retention). Run each campaign separately with its table name in place of `combined`. Exit 1 indicates a failed gate when the matrix is complete. Inspect the verdict and available disk before continuing. The [restart script](refill/restart.py) uses a fresh directory per build and valid geometry only.

```bash
export W="$PWD/artifacts/refill-replay"
mkdir "$W"
scripts=docs/reliability/2026-12-29/refill
dotnet test -c Release -p:SkipClientAppBuild=true
python3 .bin/test-platform-validation.py
python3 .bin/test-sonar-benchmark-boundary.py
python3 .bin/check-sonar-benchmark-boundary.py
bash "$scripts/reproduce.sh" prepare
dotnet publish "$W/source-guard/samples/Fibonacci" -c Release -o "$W/worker"
python3 -B "$scripts/restart.py" guard default
python3 -B "$scripts/restart.py" guard 32
python3 .bin/test-slimdata-local-chaos.py --runtime "$W/guard/SlimFaas" \
  --output "$W/chaos" --source-commit "$(cat "$W/guard.commit")" \
  --roles follower,leader,quorum --durations 1,5,10 \
  --scenarios payloads,api,files,wake,retries,chaos,restarts
bash "$scripts/reproduce.sh" combined
```

Originals are pinned outside Git at `artifacts/lts-398-refill-20261229/<campaign>/http-attempt-<block>/<role>/workload`. Each completed matrix has a JSON, CSV and Markdown publication. Journal digests were verified after Zstandard compression. The original interrupted publication is in `paused`. The recovery report SHA-256 is `850394daac65fcb99b55a34df968c1a36c2dcd7306db9c3acda9199599e2fea9`.

## Next measurement

Measure CPU during isolated, longer paced and idle windows on the retained worker at identical offered load. In `walOnly`, sampled paced batch size stayed at one operation and sampled Raft latency fell from 1.11 to 1.00 ms while CPU rose. Under steady traffic, Raft entries per acceptance nearly doubled. Count committed entries and operations by command type and measure write, flush and snapshot work separately before proposing another size. The current samples cannot attribute either cost to a specific operation.
