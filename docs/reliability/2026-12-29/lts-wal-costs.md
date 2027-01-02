# SlimFaas 1.0 LTS WAL costs at steady and low load

**29 December 2026 · FAIL.** Keep [#643](https://github.com/SlimPlanet/SlimFaas/pull/643) in draft. Keep the existing worker, WAL sizes, flush policy and 500-entry or 32 MiB snapshot triggers. The 32 KiB geometry greatly reduced steady latency on this host. Nine steady comparisons on the uninstrumented runtime exceeded the 2× limit for Raft entries per accepted message. A short period at low traffic also reproduced the CPU regression.

This follows the [worker refill experiments](lts-refill.md) for [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) and [#615](https://github.com/SlimPlanet/SlimFaas/issues/615). Every role used the **retained** worker. Each side ran the same executable on three fresh volumes. A used the unmarked macOS ARM64 default of 16 KiB, B used an explicit 32 KiB marker on each volume. No existing WAL was converted.

## When the CPU difference appears

The benchmark charges all three nodes' CPU through delivery drain to accepted messages, including background work. The previous 60-message test sampled mostly the first six seconds of paced operation. Running ten times as many requests shows how the comparison changes over time.

| Test on the uninstrumented runtime | 16 KiB CPU ms/op | 32 KiB CPU ms/op | Change | Paced checks passed |
| --- | ---: | ---: | ---: | ---: |
| 60 messages after steady (`short`) | 32.44 | 41.36 | +27.47% | 2/8 |
| 600 messages after steady (`continuous`) | 39.57 | 39.17 | -1.01% | 8/8 |
| 600 messages with idle controls (`quiet`) | 39.93 | 39.89 | -0.10% | 4/4 |

On the longer run without an inserted pause, the first six seconds reproduce the short-run difference. The 16 KiB side initially uses less CPU than it does later in the same run. A 25-second application-idle control before the paced run removes most of the initial difference. The driver also waits for metrics refreshes. The actual gap from steady completion to paced monitoring was 6.44–6.93 s without the control and 41.69–41.73 s with it on the uninstrumented runtime.

| Period | 16 KiB cores | 32 KiB cores | 16 / 32 KiB process writes, MiB/s |
| --- | ---: | ---: | ---: |
| First ~6 s of `short` | 0.277 | 0.353 | 2.27 / 2.42 |
| First ~6 s of `continuous` | 0.279 | 0.348 | 2.32 / 2.42 |
| Next ~6 s | 0.381 | 0.367 | 2.31 / 2.38 |
| Remainder including drain | 0.358 | 0.353 | 2.27 / 2.35 |
| First ~6 s of `quiet` | 0.356 | 0.352 | 2.31 / 2.39 |

The [per-period measurements](account/segments.csv) use the closest half-second process samples. Across all four `continuous` runs per size, early CPU ranged from 0.256 to 0.286 cores at 16 KiB and from 0.340 to 0.374 at 32 KiB. Median user/kernel CPU was 0.192/0.078 versus 0.230/0.123 cores. Median allocation rates were 6.47 and 6.38 MiB/s. The aggregate ThreadPool thread count fell from 45 versus 36 at the start to 23 versus 22 after about 12 s. This is a correlation. We have no thread-level attribution for the change in CPU.

In `quiet` the cluster used 0.138 versus 0.157 cores before paced traffic and 0.154 versus 0.148 afterwards. Consensus, function activity, metrics and two resource monitors continued through both idle controls. Averaging each role's adjacent idle rates and multiplying by its paced duration gives an estimated background cost of 16.42 versus 17.06 ms/op. The estimated increment was 23.51 versus 22.83 ms/op. This estimate assumes constant background activity. All verdicts use the full CPU figures.

### What the hardware counters add

We repeated `continuous` as `cycles` with per-process macOS `rusage_info_v4` counters. The [sampler](account/host_cycles.py) converts user and system ticks using the host Mach timebase. The [offline audit](account/audit.py) checks all three node identities. The time series for this separate control are in [segments.csv](account/segments.csv) and [usage.csv](account/usage.csv).

| `cycles` period | CPU cores 16 / 32 | Billion instructions/s 16 / 32 | Billion cycles/s 16 / 32 | Billion cycles per CPU second 16 / 32 |
| --- | ---: | ---: | ---: | ---: |
| Steady load and drain | 2.87 / 2.67 | 21.58 / 20.28 | 10.63 / 10.05 | 3.73 / 3.75 |
| First ~6 s paced | 0.247 / 0.326 | 1.50 / 1.40 | 0.762 / 0.739 | 3.01 / 2.27 |
| Next ~6 s paced | 0.373 / 0.336 | 1.41 / 1.41 | 0.754 / 0.753 | 2.03 / 2.27 |
| Rest of paced run | 0.362 / 0.330 | 1.47 / 1.39 | 0.786 / 0.740 | 2.15 / 2.28 |

During the first interval, the 32 KiB processes consumed more CPU time even though they executed fewer instructions and slightly fewer cycles per wall second. The observed cycles per CPU second were lower. This ratio accounts for much of the apparent cost difference during the transition. It cannot identify processor placement, clock policy or a cause for the difference between sizes. Ratios use aggregate process deltas for each run. Each column reports its own median. CPU cores use benchmark counter boundaries. OS observations used the closest host samples with up to 0.52 s endpoint skew.

The entire `cycles` paced run used 39.58 versus 36.18 CPU ms/op (-8.59%). One paced HTTP p95 comparison failed. During the preceding steady load one reference had 419 ms p99 dispatch lateness. We retained its two comparisons, including the worst observed Raft ratio of 2.22. The first block alone also exceeded 2× three times.

### Direct check of the short interval

`countedShort` repeated the 60-message test with the diagnostic runtime. CPU increased from 33.16 to 41.92 ms/op (+26.42%). All four paced comparisons exceeded the CPU limit. The [WAL observations](account/ledger.csv) recorded **zero snapshot writes** during these paced windows. Median committed entries fell from 189.5 to 185 and completed flush waits from 638.5 to 618 across the three nodes. Total elapsed time awaiting WAL flush increased from 137 to 172 ms, while append time fell from 74 to 64 ms. This rules out a higher flush count or extra snapshots as the explanation for the short test. It leaves the cost of each flush and process scheduling open.

With idle controls and 600 messages (`counted`), each side issued 600 pushes, 600 reservations, 600 worker responses, 121 key/value operations and 39 WebSocket directory operations per role. Median committed counts were 1,835 and 1,834. Both sides completed nine snapshot flushes and the aggregate WAL flush waits were 1,856 versus 1,826 ms. Paced CPU differed by -0.42%. The short CPU failure is real under its original test conditions. It cannot be extrapolated to sustained low traffic.


## Why steady Raft entries increase

The driver measures `slimdata_command_batch_raft_total` across the cluster. The [coordinator](../../../src/SlimData/SlimDataCommandBatchCoordinator.cs) increments it after replication returns with the expected number of producer responses. The diagnostics refresh can extend past the CPU window. We also counted committed command batches by index on the node with the local apply context and checked the corresponding entries on both replicas. The following table uses the `counted` build with idle controls. Each steady role had 22,800 accepted and delivered messages.

| Steady measurement | 16 KiB | 32 KiB |
| --- | ---: | ---: |
| Committed entries | 1,048.5 | 1,889.5 |
| Producer requests across entries | 2,641 | 4,354 |
| Operations across entries | 45,842.5 | 46,087 |
| Serialized entry bytes | 121,702,024 | 122,096,358 |
| Entries containing only pushes | 541 | 955 |
| Entries containing pushes and reservations, including mixed metadata | 207 | 452.5 |
| Entries containing pushes and responses, including mixed metadata | 272.5 | 460.5 |
| Pushes per push-bearing entry | 22.00 | 12.11 |
| Messages per reservation | 108.06 | 50.28 |
| Successful WAL append calls across nodes | 3,275.5 | 5,813.5 |
| Sum of append elapsed time, ms | 7,439 | 4,101 |
| Sum of WAL flush wait, ms | 3,654 | 1,382 |
| Sum of interpreter elapsed time, ms | 4,867 | 5,618 |
| Completed snapshot flushes across nodes | 12 | 10.5 |
| Sum of snapshot flush time, ms | 131 | 89 |

Counts are medians of role totals. Messages per group use pooled numerators and denominators within each side. Each side executed exactly one push and one worker response per message. **Smaller groups explain the extra entries.** The three largest increases were 414 more pure push entries, 245.5 more push/reservation entries and 188 more push/response entries. Faster append and flush completion is consistent with less time for pending requests to accumulate. The measurements do not isolate the effect of any single timer.

[Composition](account/groups.csv) assigns each entry to one group. [Operation counts](account/commands.csv) use `k` for [mutation kinds](../../../src/SlimData/SlimDataCommandBatch.cs) and `a` for [HTTP actions](../../../src/SlimData/HttpAdmission.cs). The action is a breakdown of `k12`. Adding it again would double count. The active kinds were key/value (`k1`), push (`k5`), reservation (`k6`), WebSocket directory (`k10`) and HTTP admission (`k12`, worker response `a9`). Each 25 s idle interval contained 15 WebSocket directory operations. These explain why the command counter can advance without application traffic.


## All six campaigns

The matrix runs four fresh clusters in A-B-B-A order and compares each candidate with both surrounding references. It repeats a contradictory block once. Percentages below use medians of role values on each side within a campaign. The gate uses individual comparisons. Failed checks are listed in sync, steady async latency/throughput, burst, paced and resource order. The resource check includes paced and burst resources, so failures overlap.

| Campaign | Steady HTTP p99 | Steady arrival p99 | Steady CPU/op | Steady RSS | Raft/op | Paced CPU/op | Failed checks | Pairs passed | Controls failed | Verdict |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: | ---: | --- |
| quiet | -69.6% | -77.5% | -6.5% | -9.4% | +89.5% | -0.1% | 0 / 0 / 0 / 0 / 0 | 4/4 | 1/2 | PASS |
| counted | -64.7% | -78.6% | -5.9% | -9.5% | +80.0% | -0.4% | 0 / 0 / 2 / 0 / 0 | 2/4 | 2/2 | FAIL |
| continuous | -68.7% | -84.3% | -8.2% | -14.2% | +85.8% | -1.0% | 3 / 0 / 0 / 0 / 2 | 4/8 | 3/4 | FAIL |
| short | -69.7% | -83.7% | -6.8% | -12.8% | +84.5% | +27.5% | 1 / 0 / 1 / 6 / 6 | 1/8 | 4/4 | FAIL |
| countedShort | -72.8% | -82.4% | -5.9% | -16.3% | +107.8% | +26.4% | 0 / 0 / 0 / 4 / 4 | 0/4 | 2/2 | FAIL |
| cycles | -72.4% | -86.8% | -5.7% | -15.9% | +93.5% | -8.6% | 2 / 0 / 6 / 1 / 5 | 1/8 | 4/4 | FAIL |

The [official comparisons](account/comparisons.csv) use `compare --criteria non-regression` with unchanged limits of 10% throughput, latency and peak RSS regression, 20% CPU regression and 2× Raft entries per accepted message. Of 18 [same-size, same-binary controls](account/controls.csv), 16 failed at least one check. The absolute gate still applies. We cannot infer a general speedup or a change in delivery guarantees from these tests.

For example, `continuous` measured 1,897.8 versus 1,897.9 steady accepted/s. HTTP p50/p95/p99 fell from 20.63/69.58/109.14 to 11.30/21.51/34.17 ms and arrival p99 fell from 487.15 to 76.29 ms. Steady CPU decreased from 1.642 to 1.506 ms/op, peak RSS from 701 to 601 MiB and drain from 1.295 to 1.240 s. Allocation rose from 225,018 to 245,261 B/op. Two of eight Raft ratios exceeded 2×. The [sync normalization](account/normalization.csv) also fails three pairs. In block 1 A1/B3, gateway p99 rose 9.45% and direct p99 fell 0.63%. Subtracting these percentiles from separate windows raised added p99 by 15.44%.

See the [raw run measurements](account/http.csv), [medians](account/medians.csv), [GC, queue, disk and host samples](account/windows.csv) and [per-node batching levels](account/tiers.csv). Paced `continuous` roles sampled one change in the leader's batching level. Which node receives the local connection can change how many mutations the leader processes. The previous [historical comparisons](../2026-12-28/lts-final.md#long-profile) and [streaming TTFB](../2026-12-28/lts-final.md#http-admission) cover different workloads. This study adds no streaming, long-duration LTS, Kubernetes, Linux or fault-recovery qualification.

## Evidence and limits

- All **871,920 measured messages** (820,800 steady, 36,000 burst and 15,120 paced) were accepted and delivered without recorded failure, loss or duplicate. Across 15,063,711 journal intents, all had responses with no non-2xx, unknown or untransmitted requests. The [36 separate scale checks](account/checks.csv) accepted 200 messages each, reached one ready replica in 2.07–5.20 s, four in 4.16–9.44 s and drained in 18.26–22.23 s.
- [Dispatch schedules](account/schedule.csv) recorded 1,899.76–1,900.18 sends/s per steady role. Schedule lateness p99 varied from 1.85 to 419.15 ms. The outlying `cycles` block 2 A1 had interior seconds ranging from 1,581 to 2,339 sends and up to 476 ms lateness. No sampled swap, thermal alert, missing lease or leadership change occurred. Monitoring can miss shorter stalls.
- The [diagnostic overlay](account/ledger.py) runs on an archived source tree. Across [24 node files](account/nodes.csv), the audit matched 20,494 committed entries. It checked for consecutive indices within each interval and verified term, command ID, length, producer count, operation counts by kind and response summary on all three nodes. It checked the leader window against 193,040 pushes, reserved items and worker responses with no rejected operations, duplicate producer or sequence gap. This verifies aggregate composition. It does not compare the serialized bytes of every entry. Whole-file totals can differ at shutdown. The analyzer requires all three observations to cover each measured interval.
- Append, commit, completed WAL flush waits and snapshot writes are timed separately. A follower can append a range. A flush wait may share underlying work, and a commit or append can overlap another node's wait. Sums of elapsed times across nodes cannot be interpreted as CPU time, physical fsync counts or end-to-end delay. Process writes include work outside the WAL. Only the diagnostic builds write probe logs.
- The [build manifest](account/builds.csv) records actual binaries, driver, matrix and original file index SHA-256 digests. The checkout was `51758c99f19584f71baf37f4118e6b8e82136bdb`. Runtime G (`guard`) was built from `4e63871b67436d5210a934504bccc9d8abf838a1`, Release Native AOT with dashboards skipped on macOS ARM64, SDK 11.0.101. The `meter` build adds only the diagnostic overlay. The existing MemoryPack.Core and System.Configuration.ConfigurationManager publish warnings remain. The [controller, workload and MemoryLab](../2026-12-28/final/tools.csv) were unchanged.
- Both drivers start from `741cd725a739364c57ac3bf77b61c9d6016db595` with the same [fixed scheduling](slots/driver.py). The [idle overlay](account/idle.py) inserts controls before and after the paced run only for `quiet` and `counted`. The other driver runs the normal sequence, including all metrics refreshes. The [macOS sampler](account/host_usage.py) records v2 counters except for `cycles`. Each campaign held the runtime binary, sampler and driver version constant.

## Validation

The local Release suite passed all 3,117 tests. The ten [accounting tests](account/test_audit.py), 61 platform validation tests and ten benchmark boundary tests passed. The documentation site passed 17 tests and its 24-page static export. We regenerated all six driver configurations from the checked-in replay script and compared them with the measured configurations after normalizing the output root.

## Reproduction

Run the [replay script](account/reproduce.sh) from the root with a fresh absolute output directory on macOS ARM64. Allow space for both native builds, the journals, state and [disk reserve](../../benchmarking.md#benchmark-and-evidence-retention). Each comparison runs separately with LocalTcpGateway, 4 KiB payloads, a 12 s load after 3 s warmup, one repetition, 256 clients maximum, a steady target of 1,900/s, paced C1 at 100 ms intervals and a burst of 1,000 at C64. A complete failed matrix returns exit 1. Inspect the result, stop status and disk space before the next command.

```bash
export W="$PWD/artifacts/wal-cost-replay"
mkdir "$W"
scripts=docs/reliability/2026-12-29/account
python3 -B "$scripts/test_audit.py"
bash "$scripts/reproduce.sh" prepare
bash "$scripts/reproduce.sh" quiet
bash "$scripts/reproduce.sh" counted
bash "$scripts/reproduce.sh" continuous
bash "$scripts/reproduce.sh" short
bash "$scripts/reproduce.sh" countedShort
bash "$scripts/reproduce.sh" cycles
```

Originals are pinned outside Git at `artifacts/lts-398-account-20261229/<campaign>/http-attempt-<block>/<role>/workload` with sibling host samples and diagnostic node logs. The six offline JSON, Markdown and CSV publications have no reported gaps. Original request journal digests were verified after compression. Preflight holds occurred before measurements for disk headroom and an output path collision. No timed role was interrupted.

## Next decision

Keep 32 KiB experimental. The most direct remaining target is producer grouping during steady traffic. Measure how often multiple pushes are already pending when the next leader batch begins, then test combining ready work within the existing deadline, byte and ordering limits. Verify the effect on both short transitions and longer paced runs and repeat on a second platform before considering any change to the default.
