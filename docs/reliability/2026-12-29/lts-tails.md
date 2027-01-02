# SlimFaas 1.0 LTS investigation at 64 clients, 29 December 2026

**Release verdict — FAIL.** Keep [#643](https://github.com/SlimPlanet/SlimFaas/pull/643) in draft. The largest HTTP delays occur while a producer waits for its previous batch and while the leader replicates the current batch. A larger write-ahead log (WAL) chunk reduces both delays on this Mac, but can leave many more messages waiting for a worker. Neither tested size met all the existing guardrails. No runtime, persistence format, dependency, snapshot interval or benchmark threshold changed.

This follow-up to the [LTS qualification](../2026-12-28/lts-final.md) covers the 4 KiB steady asynchronous HTTP tail at concurrency 64. The driver also ran direct HTTP, synchronous proxy, paced, burst and scaling cases. The earlier historical, stable-release, admission, memory and recovery comparisons retain their original scope.

## What reproduced

The [earlier 12 s control](../2026-12-28/final/http.csv) recorded an 11.48% increase in median per-run HTTP p99, from 83.18 to 92.73 ms. In the new uninstrumented `replay` it rose **0.56%**, from 73.14 to 73.55 ms. Both measurements use the same release executables. In this repeat the first candidate reached 83.14 ms, above both references (72.37 and 73.92 ms). The second reached 63.97 ms, below both. Arrival p99 rose 9.57% in the median. Two of four steady comparisons and all four bursts failed. Both same-binary controls failed at least one check. The size of a source-specific penalty remains **INCONCLUSIVE**.

The [raw results](tails/http.csv) include every measured role. These are medians of role statistics within each campaign. Each change uses its own enclosing controls. The 16 KiB rows use the unmarked macOS default on a 16 KiB page host. Each alternative used fresh volumes on all three nodes.

| Campaign and binary | WAL | Accepted/s | HTTP p50 / p95 / p99 ms | Arrival p99 ms | CPU ms/op | Peak MiB | Allocated KiB/op | Raft/op | Drain s |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| replay C | 16 KiB | 2,142 | 27.17 / 45.97 / 73.14 | 186.24 | 1.542 | 672.6 | 219.9 | 0.0335 | 1.43 |
| replay D | 16 KiB | 2,128 | 27.42 / 46.47 / 73.55 | 204.07 | 1.586 | 669.6 | 213.7 | 0.0335 | 1.29 |
| wal32 D | 16 KiB | 2,098 | 27.71 / 47.92 / 81.26 | 198.04 | 1.558 | 657.1 | 215.6 | 0.0334 | 1.42 |
| wal32 D | 32 KiB | 3,226 | 18.59 / 29.67 / 39.11 | 187.81 | 1.258 | 687.4 | 216.6 | 0.0332 | 1.38 |
| wal64 D | 16 KiB | 2,093 | 27.90 / 46.74 / 73.06 | 206.96 | 1.561 | 660.8 | 215.5 | 0.0335 | 1.31 |
| wal64 D | 64 KiB | 3,631 | 16.48 / 26.54 / 35.49 | 276.75 | 1.150 | 714.5 | 218.0 | 0.0341 | 1.31 |

- **32 KiB** gained 53.75% throughput, cut HTTP p99 51.87% and CPU/op 19.30%, and reduced median arrival p99 5.16%. Arrival p99 still reached 362.86 ms in one role. One steady memory comparison rose 12.01%. Five paced memory comparisons rose 11.12–15.77%. The paced median peak increased 12.18%. Only one overall pair passed.
- **64 KiB** gained 73.47% throughput and cut HTTP p99 51.43% and CPU/op 26.35%. Median arrival p99 **rose 33.72%**, with a worst run of 523.84 ms. Three steady and five burst checks failed. Only one overall pair passed.
- **Default geometry** remains unchanged. The burst regression in `replay` includes −15.29% acceptance throughput and +40.27% arrival p95. The other campaigns retain their own [paced, burst and steady medians](tails/medians.csv). A closed loop sends more messages when acceptance gets faster. This experiment cannot predict delivery at a fixed offered rate.

## Where the HTTP time goes

The `trace` diagnostics joined **203,296 of 203,296** measured successful steady requests by driver request ID, journal exchange, HTTP 202 queue element ID, producer generation and sequence, batch request ID, and committed Raft term and index. The analysis matched the reservation by element ID. It recomputed each role's interpolated HTTP p99 and split the requests at that value. These are request-weighted **mean durations within the same cohort**. They are not sums of independently measured percentiles.

| Stage in ms | C below p99 | C slowest 1% | D below p99 | D slowest 1% |
| --- | ---: | ---: | ---: | ---: |
| Requests | 100,117 | 1,013 | 101,143 | 1,023 |
| Total HTTP | 29.96 | 74.87 | 29.59 | 83.42 |
| Waiting for previous producer response | 10.83 | 34.14 | 10.77 | 32.59 |
| Remaining local wait to handler | 0.24 | 0.21 | 0.21 | 0.27 |
| Leader queue before the window | 0.61 | 4.79 | 0.64 | 7.49 |
| Remaining leader coalescing | 2.58 | 2.66 | 2.55 | 2.76 |
| Replication call to start of local interpretation | 10.04 | 23.91 | 9.81 | 29.00 |
| Local interpretation | 1.12 | 2.30 | 1.05 | 1.70 |
| Earlier replication overlapping the two queue waits | 8.90 | 33.44 | 8.90 | 33.46 |

The last row overlaps other rows. For D, 33.46 ms of the 40.08 ms spent behind the previous producer and in the leader queue coincided with earlier replication. The 5 ms local deadline cannot bypass an outstanding ordered producer batch. The remaining leader window accounted for 2.76 ms on average. These results argue against further shortening the batching windows. The replication interval includes scheduling, I/O, consensus and the start of application. It cannot separate a quorum round trip from filesystem time.

[All components](tails/trace-cohorts.csv) include serialization, network and driver time. The 2,036 slow requests share [143 push entries](tails/trace-slow-entries.csv). They are correlated observations. A snapshot serialization interval on at least one node overlapped queueing through application for 923 of 2,036 slow requests and 1,519 of 201,260 others. Longer requests have more opportunity to overlap. This association alone cannot establish cause.

The CSV columns from `to_gateway` through `driver` partition HTTP duration in milliseconds. `previous` ends at validation of the preceding producer response, clipped to start at enqueue. `leader_queue` ends when the leader opens the window. A late join pays only the remaining `coalesce` time. `driver` is the residual outside journal intent through response headers. The gateway leg includes the initial journal write. `leader_pause` is the difference in cumulative GC pause counters between leader readiness and replication return. Snapshot and GC observations can overlap other stages. The [queue summary](tails/trace-queues.csv) measures waiting after application separately. HTTP time to first byte was outside this profile.

## Snapshot I/O and worker backlog

The first probe ends its snapshot interval before the forced flush. The [snapshot implementation](../../../src/SlimData/SlimPersistentState.Snapshots.cs) schedules the write after application. The next entry waits for completion and publication. A second diagnostic (`geometry`) measured scheduling, creation and serialization, flush through `Flush(flushToDisk: true)`, and the next entry's wait including commit. It also read the queue ID directly at worker transport entry. It joined **275,914 of 275,914** steady requests on D.

| Diagnostic on D | Default 16 KiB | Fresh 64 KiB |
| --- | ---: | ---: |
| Measured messages | 100,818 | 175,096 |
| Mean replication to local interpretation | 10.22 ms | 3.61 ms |
| Mean wait behind previous producer | 11.34 ms | 3.15 ms |
| Mean applied push to applied reservation | 58.61 ms | 171.06 ms |
| Mean applied reservation to transport entry | 9.46 ms | 10.27 ms |
| Largest number of measured messages awaiting reservation | 420 | 1,803 |
| Leader snapshots started during HTTP load | 15 | 28 |
| Median / maximum leader flush | 8.54 / 113.17 ms | 8.28 / 20.68 ms |
| Maximum next-entry wait on leader | 97.40 ms | 20.62 ms |

At 16 KiB, 5 of 15 leader waits overlapped a flush, with at most 92.03 ms of overlap. Across slow requests the mean intersection of queueing through application with the leader's next-entry wait was 13.97 ms, including 6.22 ms during the current replication interval. At 64 KiB those values were 1.36 and 0.31 ms. Some spikes therefore coincide with a real persistence wait. Most leader flushes completed before the next apply began. The data do not establish that the WAL chunk size alone caused the longest flush.

The [reservation records](tails/geometry-queues.csv) show where the faster ingress accumulated work. In the worst 64 KiB role, reservation p99 reached 511.14 ms while the subsequent transport-entry p99 was 22.38 ms. The latter ends before the target receives the request. Across both sizes, 3,199 pushes and reservations shared an entry. Their measured internal delay is zero at this resolution. The backlog calculation nets same-entry changes before counting pending IDs and excludes warm-up traffic.

[Snapshot cycles](tails/geometry-cycles.csv), [request cohorts](tails/geometry-cohorts.csv) and [slow entries](tails/geometry-slow-entries.csv) are diagnostics. The instrumented arrival p99 rose 101.58% in the median, compared with 33.72% without probes. The absolute effect is sensitive to the run and instrumentation. The next experiment should hold the accepted rate constant across fresh WAL sizes, then measure worker slot availability, callback completion and committed pop cadence as the rate increases. Retain the closed-loop release gate alongside that diagnostic.

## All guardrails and integrity

Each ABBA block compared each candidate with both surrounding references using `compare --criteria non-regression`. The matrix repeated a contradictory block once. The limit remained 10% for throughput, latency and memory, 20% for CPU and 2× for Raft entries per message. The table counts failed checks. The resource column covers steady and shaped traffic together, so failures can overlap.

| Campaign | Comparison | Pairs passed | Sync failures | Steady async failures | Paced failures | Burst failures | Resource failures | Same-binary failures | Verdict |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| trace | C → D with probes | 1/8 | 2 | 3 | 0 | 7 | 0 | 3/4 | FAIL |
| geometry | D with storage probes, 16 → 64 KiB | 0/8 | 6 | 7 | 3 | 5 | 3 | 3/4 | FAIL |
| wal64 | D, 16 → 64 KiB | 1/8 | 2 | 3 | 1 | 5 | 3 | 3/4 | FAIL |
| wal32 | D, 16 → 32 KiB | 1/8 | 0 | 2 | 5 | 2 | 6 | 2/4 | FAIL |
| replay | C → D, defaults | 0/4 | 0 | 2 | 0 | 4 | 0 | 2/2 | FAIL |

[Every comparison](tails/comparisons.csv) and [same-binary controls](tails/controls.csv) include adverse results. In `wal64` block 2, A1 vs B2, raw sync p99 increased 2.39% while direct p99 fell 20.58%. Subtracting these percentiles measured in different windows increased the normalized p99 by 31.26%. The [raw and normalized series](tails/normalization.csv) keep that official failure visible.

All 36 roles delivered all **1,157,698** measured async messages once in nominal operation (1,110,898 steady, 10,800 paced, 36,000 burst). The [scaling checks](tails/checks.csv) separately accepted 200 messages per role, reached one ready replica in 2.07–5.24 s, four in 4.16–8.37 s and drained in 18.17–21.24 s. Among 15,498,110 journal intents, [two canceled metrics reads](tails/unknown.csv) have unknown outcomes. All measured pushes had responses. The [180 monitoring windows](tails/windows.csv) show no sampled swap usage, thermal warning, missing lease or leader change. One-second samples cannot exclude shorter stalls.

## Evidence and reproduction

C is `741cd725a739364c57ac3bf77b61c9d6016db595` and D is `9e577094656d9953d6d559610287037b9206afd5`. The checkout at measurement was `8ad4d5a82af6e330a574b19bb5e3b40a8acdd265`. See the [binary and matrix hashes](tails/builds.csv), [common driver, controller and package hashes](../2026-12-28/final/tools.csv) and [per-node probe hashes](tails/probes.csv). The driver SHA-256 was `01c231ff5d303289d0a45ae9d9fd17d289481adb6ce9a4294fff14bc44048d4d`. All runs used .NET SDK 11.0.101, Release Native AOT on macOS ARM64, three fresh processes, LocalTcpGateway, the default 500-entry or 32 MiB snapshot interval and identical dependencies.

The [reproduction script](tails/reproduce.sh) applies the [timing overlay](tails/instrument.py) and [storage extension](tails/storage.py) only to disposable source archives. Both introduce timing and allocation overhead. The first overlay has no usable worker transport ID at the normal log level. The storage extension reads it explicitly. Process termination truncated the final buffered line in all 48 node files. The [analyzer](tails/analyze.py) requires coverage beyond the measured HTTP window on each node, complete request and reservation links, consistent clocks and ordered boundaries. It discards the incomplete final line. No claim is made for full instrumentation of the later scaling phase. Raw journals independently cover that phase.

Run from the repository root with ample free space for five publishes, retained state, raw journals and the [20 GiB reserve](../../benchmarking.md). The common workload arguments were `--duration 12 --warmup 3 --repetitions 1 --payload-bytes 4096 --concurrency 64 --async-paced-messages 300`. The script runs one campaign per invocation and returns its matrix exit code. Review the saved results after each invocation. A recorded gate failure returns 1.

```bash
export W="$PWD/artifacts/lts-398-tails-reproduction"
mkdir "$W"
touch "$W/.keep"
scripts=docs/reliability/2026-12-29/tails
python3 -B "$scripts/test_analyze.py"
bash "$scripts/reproduce.sh" prepare
bash "$scripts/reproduce.sh" trace
bash "$scripts/reproduce.sh" geometry
bash "$scripts/reproduce.sh" wal64
bash "$scripts/reproduce.sh" wal32
bash "$scripts/reproduce.sh" replay
```

Original artifacts are pinned under `artifacts/lts-398-tails-20261229/<campaign>/http-attempt-<block>/<role>/workload`. Journals were compressed with Zstandard after shutdown and verified against the original SHA-256. Probe directories are `probes` and `storage-probes`. Use the original `trace` or `geometry` campaign path followed by its probe directory and a fresh output directory with `python3 -B analyze.py`. Add `--storage` for `geometry`. The raw traces contain local identifiers and stay outside Git. No campaign remains active.
