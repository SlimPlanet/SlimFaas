# SlimFaas 1.0 LTS worker confirmations, 29 December 2026

**Release verdict — FAIL.** Keep [#643](https://github.com/SlimPlanet/SlimFaas/pull/643) in draft. Keep the existing limit of 128 concurrent confirmations per group and the platform WAL default. Across 13 campaigns, all 2,581,897 measured asynchronous messages arrived once. Both experiments improved delivery latency under load. Neither cleared the existing performance checks.

This extends the [64-client investigation](lts-tails.md) for [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) and [#615](https://github.com/SlimPlanet/SlimFaas/issues/615). The [historical comparisons, memory cycles, admission, TTFB and production recovery](../2026-12-28/lts-final.md) still apply to the unchanged runtime D. This follow-up isolates worker time, then tests the worker and write-ahead log (WAL) separately and together. The experimental builds have no new Kubernetes, Linux, failure recovery or long-duration qualification.

## What holds a slot

After dispatch, the target replies quickly. The worker must still persist its response. At 1,900 requests/s with the default WAL, target transport took **1.61 ms** while the worker held the slot for **62.82 ms**. Of that time, **53.80 ms** elapsed after the target finished. The largest components were waiting for the worker to collect the completion and waiting for its durable response.

[Per-role timings](slots/slots.csv) below use medians of role means in milliseconds. Each role ran three fresh native processes. The probes add CPU, I/O and allocations. Independently computed medians need not sum to the total.

| Offered/s | WAL KiB | Push to reservation | Reservation to send | Transport | Done to collection | Producer wait | Batch start to apply | Apply to validation | Validation to release | Total slot hold |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,400 | 16 | 20.59 | 3.20 | 1.97 | 18.84 | 5.87 | 9.78 | 0.22 | 0.20 | 39.87 |
| 1,400 | 32 | 11.44 | 1.87 | 1.39 | 11.80 | 4.30 | 5.96 | 0.20 | 0.15 | 25.77 |
| 1,900 | 16 | 103.25 | 7.10 | 1.61 | 28.77 | 9.39 | 14.95 | 0.28 | 0.37 | 62.82 |
| 1,900 | 32 | 14.18 | 2.77 | 1.28 | 10.85 | 4.29 | 6.72 | 0.20 | 0.17 | 26.25 |

The [worker](../../../src/SlimFaas/Workers/SlimQueuesWorker.cs) drains completed requests before reading the dispatch snapshot. For these requests the reservation carries a dispatch token. Completion uses `HttpAdmissionAction.WorkerResponse`. The first calibration (`low`) traced `ListCallback`, so it only measures through transport. The corrected probe follows response publication, batch membership, leader application, validation and removal from the local active set. Batch start to apply includes serialization, waiting and replication. Total slot hold runs from reservation application to local release. The CSV also records response construction and the shorter interval ending at response application.

At 1,900/s the worker saw **zero** snapshots with pending work and no free slots. Reconstructing the intervals between snapshots shows all 256 durable slots occupied for **13.73–20.51%** of elapsed time with 16 KiB, versus **0–0.53%** with 32 KiB. The median of role means was 123.6 versus 48.8 messages per reservation and the mean interval between reservation applications fell from 65.62 to 25.81 ms. At 16 KiB, 53.0% of pending message time overlapped a response group in progress, 38.4% overlapped a reservation operation and 30.8% coincided with all slots occupied. These percentages can overlap. They integrate time per pending ID against the union of each type of interval.

## What doubling the group changes

The [one-line experiment](slots/cap.diff) raises the maximum number of pending `CompleteAsync` calls from 128 to 256. It leaves function capacity, token checks, grouping by function, retry logic, persistence and the initial queue prefix unchanged. A group waits for all its confirmations. The worker observes new arrivals on the next pass. The experiment ran only in isolated source archives.

At a requested 1,900/s with the same 16 KiB WAL and probes (`group16`), the analyzer reconstructed each pass from the captured initial count and ordinal of every completion. It checked the release of each group against its last validation. The two sides saw different populations of large passes. The timings are descriptive and do not pair individual requests across runs.

| In passes with more than 128 completions | Limit 128 | Limit 256 |
| --- | ---: | ---: |
| Large passes / all passes | 244 / 868 | 195 / 985 |
| Passes requiring a second group | 244 | 0 |
| Messages beyond position 128 | 17,338 | 12,468 |
| First collection to last release, mean ms | 55.27 | 32.58 |
| First 128, target done to release, mean ms | 61.71 | 70.42 |
| Later messages, target done to collection, mean ms | 32.69 | 7.67 |
| Later messages, target done to release, mean ms | 63.98 | 41.31 |

The larger group removes one wait for later completions. **The first 128 wait longer for release** in the large-pass cohort. Across all passes, mean slot hold fell from 55.15 to 51.01 ms while p99 rose from 209.71 to 220.80 ms. The HTTP p99 increased 10.56% and the arrival p99 fell 12.77%. The second block had much more generator lag. All four same-binary controls failed at least one check. The size of an HTTP penalty attributable to this code remains **INCONCLUSIVE**.

The next experiment should measure whether the worker can start the next reservation after the first group commits while it still owns the unconfirmed remainder. First verify the existing generation, retry, per-pod and leadership checks with blocked, failed and superseded responses. A slot remains owned until its own confirmation is safe. Compare large and small passes separately and repeat the burst controls before retaining any change.

## Uninstrumented comparisons

These are steady asynchronous [medians](slots/medians.csv) of [per-process-run statistics](slots/http.csv). Rate is accepted messages/s. CPU is three-node ms per accepted message through drain. Memory is the sampled peak of the summed working sets. Allocation comes from the nearest monitoring samples. At fixed rates the driver limits load, so a lower arrival p99 can coexist with similar acceptance throughput.

| Run | WAL KiB / group | Accepted/s | HTTP p50 / p95 / p99 ms | Arrival p99 ms | CPU ms/op | Peak MiB | Allocated KiB/op | Raft/op | Drain s |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| cap16 | 16 / 128 | 1,898 | 21.07 / 72.27 / 110.97 | 412.39 | 1.630 | 687.1 | 219.3 | 0.0432 | 1.18 |
| cap16 | 16 / 256 | 1,897 | 21.29 / 68.24 / 106.16 | 260.78 | 1.650 | 703.1 | 217.9 | 0.0433 | 1.30 |
| cap32 | 32 / 128 | 2,996 | 16.38 / 34.34 / 48.35 | 240.26 | 1.279 | 716.4 | 218.7 | 0.0368 | 1.28 |
| cap32 | 32 / 256 | 2,995 | 15.41 / 37.53 / 51.23 | 170.41 | 1.286 | 714.9 | 218.1 | 0.0375 | 1.19 |
| closed | 16 / 128 | 2,127 | 27.57 / 45.95 / 65.65 | 170.28 | 1.549 | 667.2 | 215.1 | 0.0334 | 1.24 |
| closed | 16 / 256 | 2,094 | 28.00 / 47.42 / 74.16 | 143.29 | 1.557 | 667.2 | 214.3 | 0.0334 | 1.30 |
| closed32 | 32 / 128 | 3,208 | 18.63 / 30.38 / 40.46 | 223.55 | 1.264 | 680.5 | 216.1 | 0.0338 | 1.26 |
| closed32 | 32 / 256 | 3,200 | 18.82 / 29.65 / 38.33 | 85.09 | 1.277 | 676.3 | 215.7 | 0.0335 | 1.20 |
| both | 16 / 128 | 2,146 | 27.15 / 46.44 / 70.12 | 179.01 | 1.561 | 669.6 | 215.6 | 0.0336 | 1.17 |
| both | 32 / 256 | 3,207 | 18.83 / 29.28 / 39.57 | 84.02 | 1.277 | 688.5 | 214.9 | 0.0336 | 1.26 |
| repeat16 | 16 / 128 | 2,105 | 27.63 / 48.77 / 73.86 | 192.41 | 1.572 | 663.5 | 215.4 | 0.0335 | 1.30 |
| repeat16 | 16 / 256 | 2,130 | 27.32 / 47.87 / 69.52 | 130.46 | 1.592 | 666.8 | 213.8 | 0.0331 | 1.30 |
| walcheck | 16 / 128 | 2,162 | 26.93 / 45.93 / 71.51 | 205.20 | 1.565 | 660.2 | 215.9 | 0.0336 | 1.30 |
| walcheck | 32 / 128 | 3,189 | 18.78 / 29.65 / 39.73 | 172.82 | 1.267 | 702.2 | 215.9 | 0.0335 | 1.32 |
| native1900 | 16 / 128 | 1,897 | 19.73 / 64.69 / 104.77 | 393.30 | 1.645 | 693.1 | 218.9 | 0.0455 | 1.17 |
| native1900 | 32 / 128 | 1,898 | 11.56 / 22.36 / 32.46 | 76.18 | 1.503 | 596.1 | 235.2 | 0.0799 | 1.23 |

- **Group only, default WAL.** At 1,900/s (`cap16`), median arrival p99 fell 36.76%. Paced HTTP p95 rose 12.32% and five paced checks failed. At 64 clients, all 12 arrival p99 comparisons improved. Median HTTP p99 rose 12.96% in `closed` and fell 5.89% in `repeat16`. The repeat failed four bursts, with throughput down as much as 29.97%. This is insufficient support for making the change permanent.
- **Group only, 32 KiB.** At 3,000/s (`cap32`) arrival p99 fell 29.07% in the median. One pair regressed 27.14%. At 64 clients (`closed32`) arrival p99 fell 61.94%, with all eight steady latency checks passing and three burst failures.
- **WAL only.** At 1,900/s (`native1900`), HTTP p99 fell 69.02%, arrival p99 fell 80.63%, CPU/op fell 8.64% and peak memory fell 14.00%. Raft entries per message increased 75.65%, allocation increased 7.47% and paced CPU/op rose 20.41%. The corresponding instrumented `steady` run reached 2.014× median Raft/op with three individual comparisons above 2×. At 64 clients (`walcheck`), acceptance rose 47.47% and arrival p99 fell 15.78%. Two paced memory checks failed at +11.23% and +13.91%, consistent with the earlier [WAL trial](lts-tails.md).
- **Both changes together.** At 64 clients (`both`), median throughput rose 49.44%, HTTP p99 fell 43.57%, arrival p99 fell 53.07% and CPU/op fell 18.20%. All eight steady checks passed. Four bursts failed, with median burst HTTP p95 up 13.70% and one comparison up 65.27%. The combined configuration failed qualification.

## How closely the driver matched the requested rates

The [driver overlay](slots/driver.py) schedules only warmup and steady async operations against the same monotonic clock with up to 256 outstanding requests. Each measured run schedules exactly 12 × rate attempts and finishes them even if the driver falls behind. A fixed-width ordinal in the request ID links each absolute deadline with the journal intent. [Actual sends](slots/schedule.csv) use the intent timestamp, before transport. The rate divides the count by time from the origin to the last intent. HTTP latency starts after the schedule wait. Per-second buckets, spill beyond 12 s and lateness expose catch-up bursts.

- In `matched`, sends ranged from 1,399.97 to 1,400.12/s. In `steady` they ranged from 1,899.84 to 1,900.06/s. In `native1900` they ranged from 1,899.85 to 1,900.09/s. The latter had p99 schedule lag of 9.75–38.04 ms at 16 KiB and 2.00–2.08 ms at 32 KiB. These match on average with different short-term arrival patterns.
- `cap16` reached 1,897.32–1,900.19/s. `cap32` reached 2,999.70–3,000.09/s with one reference lagging by 139.56 ms at p99. `group16` reached 1,899.85–1,900.10/s with lag up to 73.74 ms at p99.
- In `pressure` the default WAL achieved only 2,593–2,654 sends/s against the 3,000/s target. The two references lagged by 1.51 and 1.88 s at p99. Peak pending counts reached 27,791 and 28,398 and the median drain took 8.19 s. The 32 KiB side reached 2,999.82–3,000.03/s and drained in 1.31 s. The matrix recorded PASS. Equal-rate inference is **INCONCLUSIVE** under this saturation.

## Guardrails and coverage

Each sequential ABBA block compared each candidate with both surrounding references using `compare --criteria non-regression`. The controller repeated a contradictory block once. Limits remained 10% for throughput, latency and memory, 20% for CPU and 2× for Raft entries per message. [All pairs](slots/comparisons.csv) include 36 passing and 56 failing comparisons. The columns count failures by check. Resources cover steady and shaped cases together and can overlap other failures. [Same-binary controls](slots/controls.csv) compare A1 with A4 and B2 with B3 within each block. Thirty of 46 failed at least one check. The comparisons share runs and are statistically dependent.

| Campaign | Steady driver | Change | Passing pairs | Sync | Steady async | Burst | Paced | Resources | Failed controls |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| low | 1,900/s, partial probes | WAL | 4/8 | 0 | 0 | 0 | 4 | 3 | 4/4 |
| steady | 1,900/s, probes | WAL | 2/8 | 2 | 0 | 0 | 4 | 5 | 2/4 |
| matched | 1,400/s, probes | WAL | 5/8 | 1 | 0 | 0 | 2 | 0 | 3/4 |
| pressure | 3,000/s, probes | WAL | 4/4 | 0 | 0 | 0 | 0 | 0 | 0/2 |
| cap16 | 1,900/s | group | 3/8 | 0 | 1 | 2 | 5 | 2 | 2/4 |
| cap32 | 3,000/s | group | 3/8 | 0 | 2 | 0 | 3 | 0 | 2/4 |
| closed | 64 clients | group | 2/4 | 0 | 2 | 0 | 0 | 0 | 0/2 |
| closed32 | 64 clients | group | 3/8 | 3 | 0 | 3 | 0 | 0 | 3/4 |
| both | 64 clients | WAL and group | 3/8 | 1 | 0 | 4 | 0 | 0 | 3/4 |
| repeat16 | 64 clients | group | 3/8 | 1 | 0 | 4 | 0 | 0 | 2/4 |
| walcheck | 64 clients | WAL | 2/4 | 0 | 0 | 0 | 2 | 2 | 2/2 |
| group16 | 1,900/s, probes | group | 1/8 | 3 | 2 | 4 | 2 | 0 | 4/4 |
| native1900 | 1,900/s | WAL | 1/8 | 2 | 0 | 0 | 6 | 4 | 3/4 |

The [raw and normalized synchronous results](slots/normalization.csv) show why the distinction matters. In `closed32` block 1, A4 versus B2, gateway p99 fell 1.17% while direct p99 fell 27.38%. Subtracting these percentiles from separate windows raised the normalized value 32.16%. That comparison remains a failure.

Across 92 roles, 2,476,697 steady, 92,000 burst and 13,200 paced messages arrived with zero recorded failures, losses or duplicates. [Scale checks](slots/checks.csv) separately accepted 200 messages per role, reached one ready replica in 2.07–5.26 s, four in 4.16–7.36 s and drained in 18.19–21.20 s. Of 38,926,548 journal intents, [three canceled GETs](slots/unknown.csv) to metrics endpoints had unknown outcomes. All measured pushes had responses.

The [460 monitoring windows](slots/windows.csv) show no sampled swap usage, thermal alert, missing lease or leadership change. In steady async windows, host busy time ranged from 61.0% to 84.0%, the driver used 0.25–0.74 cores and the three nodes used 1.98–3.82 cores. Sampled ThreadPool backlog peaked at 258 in `cap32` block 2 B3. The monitoring intervals cannot exclude shorter stalls or attribute individual delays to disk or GC.

The [probe inventory](slots/probes.csv) includes 108 node files. The analyzer ignores incomplete trailing lines at shutdown. It verified **643,200** complete leader paths from reservation through target status 204 on attempt zero, applied response with matching element ID, term and local owner generation, then release. The earlier `low` trial adds 182,400 paths through transport only. Five roles had short gateway traces. Missing push membership affected 16 IDs in `steady`, 3 in `matched`, 47 in `pressure` and 42 in `group16`. A total of 132 gateway acceptance marks were absent. Journal responses remained intact. The analyzer checks that each missing push could fall in the missing time range and excludes the whole affected role from push, backlog and dispatch summaries. The slot measurements still cover all worker paths.

## Evidence and reproduction

The checkout was `aa768ac651381a12cd2edb3a4209f9732b60f585` on `perf/398-lts-qualification`. The common runtime source was D, `9e577094656d9953d6d559610287037b9206afd5`. The [build manifest](slots/builds.csv) records actual executable, driver, matrix and original file index SHA-256 digests. Source alone cannot identify the experimental builds. `final` is D, `wide` adds only [cap.diff](slots/cap.diff), `slots` adds [initial probes](slots/probe.py) to D, `worker` extends those probes for [token confirmations](slots/worker.py) and `group` combines the latter with the patch. The probes extend the [C64 overlay](tails/instrument.py). All builds used .NET SDK 11.0.101, Release Native AOT, macOS ARM64, LocalTcpGateway, identical dependencies and the default 500-entry or 32 MiB snapshot trigger. Fresh data directories on all three nodes used the unmarked 16 KiB platform default or explicit 32 KiB markers. No existing WAL was converted.

Both drivers come from `741cd725a739364c57ac3bf77b61c9d6016db595`. [Common tools](../2026-12-28/final/tools.csv) include the unchanged controller, workload runner and plain driver. The [reproduction script](slots/reproduce.sh) applies the scheduling overlay only to an archived driver. It selects the executable, driver and rate from the manifest. Each workload used `--duration 12 --warmup 3 --repetitions 1 --payload-bytes 4096`. The plain runs added `--concurrency 64 --async-paced-messages 300`. Fixed-rate runs added `--concurrency 256 --async-paced-messages 60`. Bursts used 1,000 messages at concurrency 64 in both profiles. Short paced cases are particularly sensitive to scheduling noise.

Run from the root with a fresh absolute output directory and space for six native publishes, journals, retained state and the [disk reserve](../../benchmarking.md#benchmark-and-evidence-retention). Run each campaign separately. The matrix may repeat a contradictory block once. Exit 1 records a failed gate when the matrix is complete. Inspect its verdict, evidence and free space before continuing.

```bash
export W="$PWD/artifacts/worker-slots-replay"
mkdir "$W"
scripts=docs/reliability/2026-12-29/slots
python3 -B "$scripts/../tails/test_analyze.py"
python3 -B "$scripts/test_measure.py"
bash "$scripts/reproduce.sh" prepare
bash "$scripts/reproduce.sh" low
bash "$scripts/reproduce.sh" steady
bash "$scripts/reproduce.sh" matched
bash "$scripts/reproduce.sh" pressure
bash "$scripts/reproduce.sh" cap16
bash "$scripts/reproduce.sh" cap32
bash "$scripts/reproduce.sh" closed
bash "$scripts/reproduce.sh" closed32
bash "$scripts/reproduce.sh" both
bash "$scripts/reproduce.sh" repeat16
bash "$scripts/reproduce.sh" walcheck
bash "$scripts/reproduce.sh" group16
bash "$scripts/reproduce.sh" native1900
```

Originals are pinned under `artifacts/lts-398-slots-20261229/<campaign>/http-attempt-<block>/<role>/workload`. Journals were compressed with Zstandard and verified after shutdown. The sibling `<campaign>-events` directories hold the node traces. For offline replay, decompress any `node-*.csv.zst` into a fresh directory with original filenames and check the probe digests. Run `python3 -B measure.py CAMPAIGN OUTPUT.csv --probes NODE_DIRECTORY` from the scripts directory. Add `--partial` for `low`, or omit the probes option for schedule-only analysis of a metered campaign. Raw files stay outside Git. No campaign remains active.
