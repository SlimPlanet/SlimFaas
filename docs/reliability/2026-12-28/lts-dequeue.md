# Async queue dispatch on 28 December 2026

The [subsequent qualification](lts-final.md) includes the direct long worker comparison, fairness regression tests and the final candidate.

**The 4 KiB burst passed all 12 comparisons.** The short profile passed all four pairs against the previous branch head. The extended profile passed two of eight pairs against the matched reference. Sync overhead, steady async latency and paced requests still block [#398](https://github.com/SlimPlanet/SlimFaas/issues/398). Keep [#643](https://github.com/SlimPlanet/SlimFaas/pull/643) in draft.

## What took 43 ms

The [earlier trace](lts-qualification.md#burst-profile) measured the time from the committed enqueue to sending the dequeue operation. The first matched replay found the same delay on both builds. It was 43.97 ms on `799f6044` and 43.39 ms on `6e7be373`. The first dequeue in each burst was much quicker, with mean waits of 6.98 and 2.43 ms for the messages it took. Most waiting occurred in subsequent batches. This common cost cannot explain the earlier difference between builds on its own.

The worker used the queue depth from a snapshot as an upper bound on its next dequeue. More pushes could commit before SlimData applied that dequeue. Even with free slots, those messages waited for another cycle. For example, the second dequeue of A1's first reference burst took 18 items. Another 48 had already committed by the send timestamp and were taken later. See the [matched timeline](dequeue/matched-timeline.csv) and [individual bursts](dequeue/matched-summary.csv).

[Commit 741cd725](https://github.com/SlimPlanet/SlimFaas/commit/741cd725a739364c57ac3bf77b61c9d6016db595) lets ordinary batches request up to twice the observed number when there are at least two messages and spare slots. Existing per-function and per-pod limits still apply. The proxy now counts active targets once and updates the counts as it selects each slot. SlimData still reserves only ready messages when applying the command. Single-item requests and strict or metric-filtered dequeue sizes are unchanged. The batching wait stays at 5 ms.

## Before and after with tracing

Each comparison ran A1, B2, B3 and A4 with fresh processes. Each role ran two paced sets of 100 messages and two bursts of 1,000 at concurrency 64. We matched 17,600 distinct IDs across the two comparisons, including queue reservation, worker generation, attempt, target, one transport entry and successful response headers. The [trace checks](dequeue/trace-checks.csv) identify each source and driver. The first comparison used the existing driver. The second used a fresh build of the same benchmark sources for both sides.

| Burst measurement | Before, 6e7be373 | After, 741cd725 |
| --- | ---: | ---: |
| Mean enqueue apply to reservation apply | 58.31 ms | 45.88 ms |
| Mean of per-burst p95 for that interval | 109.36 ms | 100.03 ms |
| Mean wait after enqueue apply until dequeue send | 47.12 ms | 35.21 ms |
| Mean receive to transport entry | 93.31 ms | 80.46 ms |
| Mean receive to client HTTP 202 | 28.12 ms | 27.65 ms |
| Mean dequeue commands per 1,000 messages | 8.5 | 8.0 |
| Messages sharing a Raft index for both operations | 0 of 4,000 | 110 of 4,000 |

The average time between the two committed operations fell **21.3%**. Mean time to HTTP 202 changed by less than half a millisecond. Delivery and HTTP acceptance measure different parts of the path.

The original analysis expected every dequeue index to exceed its enqueue index. For 110 messages the operations committed at the same index and term. We checked both operation IDs, their own batch and producer sequence, the applying node and the order of application. The dequeue request was already in flight when the push applied. The signed difference remains in `wait_pop`. The interval `post_commit_wait` counts zero remaining wait in those cases. The primary metric `committed_to_reserved` uses both application timestamps directly. Each run's stage p95 uses the nearest rank. Trace logging changes timing, so the release checks ran separately with it off.

| Trace comparison | Stage means | Per repetition | Bursts | Dequeues |
| --- | --- | --- | --- | --- |
| Matched reference vs prior head | [Means](dequeue/matched-means.csv) | [Stages](dequeue/matched-stages.csv) | [Summary](dequeue/matched-summary.csv) | [Timeline](dequeue/matched-timeline.csv) |
| Prior head vs new worker | [Means](dequeue/improved-means.csv) | [Stages](dequeue/improved-stages.csv) | [Summary](dequeue/improved-summary.csv) | [Timeline](dequeue/improved-timeline.csv) |

The timeline estimates free slots from the 256-slot fixture, prior reservations and already applied completion operations. `potential_earlier` counts messages applied before a dequeue send but taken later, capped at those estimated free slots. A message can have several opportunities. This estimate does not prove that the worker saw those messages when it read its snapshot.

## Normal logging and release checks

The driver used `compare --criteria non-regression` with the existing 10% throughput and latency, +20% CPU, +10% RSS and twofold Raft limits. Each candidate faced both enclosing references. A disagreement triggered one repeat of the full block. The two profiles below use different references. Only the short comparison isolates the patch in a normal logging run.

| Mean per burst run | Short before | Short after | Extended reference | Extended candidate |
| --- | ---: | ---: | ---: | ---: |
| Accepted per second | 2,271.8 | 2,282.0 | 1,641.5 | 1,860.5 |
| HTTP p95, ms | 42.48 | 39.76 | 79.35 | 59.74 |
| Arrival p95, ms | 129.21 | 110.30 | 192.52 | 143.00 |
| CPU ms per accepted message | 1.559 | 1.594 | 1.663 | 1.647 |
| Sampled peak RSS, MiB | 572.0 | 566.4 | 453.7 | 458.4 |
| Composite Raft entries per accepted message | 0.0443 | 0.0450 | 0.0440 | 0.0452 |

### Short comparison

The [four pairs](dequeue/short-comparisons.csv) passed for 4 KiB and 2 MiB steady traffic at concurrency 16, 100 paced messages and the 4 KiB burst. Each role ran three repetitions with one second of warm-up and three seconds of steady load. Mean burst arrival p95 fell **14.6%**, HTTP p95 fell 6.4%, throughput rose 0.45% and CPU per acceptance rose 2.2%. Steady 2 MiB acceptance fell from 142.0 to 139.0 messages/s. Individual pairs determine the verdict.

All 59,571 measured async messages had one delivery each. Of 1,353,322 exchanges, three cancelled metrics GETs on A1 remained unknown. The other exchanges returned HTTP/1.1 success headers. There were 4,721 internal file auto-pull warnings, 11 range pull warnings and two metadata read warnings. These counts do not identify failed client operations. See [measurements](dequeue/short-http.csv) and [checks](dequeue/short-checks.csv).

### Extended comparison

Here A was `799f6044`, the [matched reference](lts-follow-up.md#build-identity-and-replay) based on `bfa2de56`. B was `741cd725` including the changes from [#642](https://github.com/SlimPlanet/SlimFaas/pull/642). Each role used one repetition, 4 KiB, concurrency 16, five seconds of warm-up and 60 seconds per steady path. The driver followed with 600 paced messages at 100 ms intervals and a 1,000-message burst.

| Pair | Block 1 | Block 2 |
| --- | --- | --- |
| A1 vs B2 | PASS | FAIL, steady async rate −12.60%, HTTP p99 +65.01% and arrival p99 +44.42% |
| A1 vs B3 | PASS | FAIL, added sync p99 +32.21% and paced CPU +39.09% |
| A4 vs B2 | FAIL, added sync p99 +17.25%, paced HTTP p95 +31.98% and arrival p95 +21.00% | FAIL, steady async rate −19.57%, HTTP p99 +156.85% and arrival p99 +110.79%, paced HTTP p95 +28.29% and arrival p95 +23.78% |
| A4 vs B3 | FAIL, added sync p99 +16.55% | FAIL, steady async HTTP p99 +42.13% |

All eight burst checks passed. The [pair results](dequeue/extended-comparisons.csv) show the aggregate async resource failure on A1 vs B3 in block 2. The paced CPU rose from 32.77 to 45.58 ms per acceptance. Against A4 at 46.37 ms, the same candidate passed that check.

For sync, the driver subtracts direct percentiles from gateway percentiles and normalizes throughput by the direct rate. In block 1, raw sync p99 was 3.310 ms on A4 and 3.313 ms on B2. Direct p99 was 1.662 and 1.380 ms, respectively. That small raw change became a 17.25% overhead miss. In block 2, B2 also had substantially slower raw measurements, with direct p99 at 2.370 ms and steady async HTTP p99 at 66.41 ms. We retained the entire block. The observations cannot isolate a single cause. The next comparison should repeat the extended profile directly against `6e7be373` with host CPU and disk activity recorded alongside each path.

All 540,621 measured async messages had one delivery each. The 13,812,916 journaled exchanges returned HTTP/1.1 success headers. The two profiles together accepted 2,400 scale-out messages and had no scale-out timeouts. The reported CPU and sampled peak RSS cover the three runtime nodes including probes and consensus. Async CPU includes drain. The generator and function processes are separate. See [measurements and windows](dequeue/extended-http.csv) and [checks](dequeue/extended-checks.csv).

## Replay and evidence

Use macOS arm64, SDK 11.0.101 and three Native AOT nodes. The measurement host ran macOS 26.7.3 with 14 CPUs and 48 GiB. Publish the three builds in separate worktrees and use the [matched configuration procedure](lts-qualification.md#reproduction-and-retained-evidence). Supply the following roles and workload arguments in separate matrix configurations. Keep each block serial and preserve failed attempts.

| Campaign | A | B | Workload arguments |
| --- | --- | --- | --- |
| Short | `6e7be373` | `741cd725` | `--duration 3 --warmup 1 --repetitions 3 --payload-bytes 4096,2097152 --concurrency 16` |
| Extended | `799f6044` | `741cd725` | `--duration 60 --warmup 5 --repetitions 1 --payload-bytes 4096 --concurrency 16 --async-paced-messages 600` |

For diagnostic runs only, use the following environment on each invocation of `.bin/run-platform-workload.py --suite http`. Supply the runtime, source commit, common driver, MemoryLab and a fresh output directory for each role. Set `--duration 1 --warmup 1 --repetitions 2 --payload-bytes 4096 --concurrency 1`. The two fixed shapes retain their own concurrency of 1 and 64.

```bash
env \
  Logging__Console__FormatterOptions__TimestampFormat=O \
  Logging__Console__FormatterOptions__UseUtcTimestamp=true \
  Logging__LogLevel__SlimFaas.Endpoints.AsyncFunction=Trace \
  Logging__LogLevel__SlimFaas.SlimQueuesWorker=Trace \
  Logging__LogLevel__SlimFaas.SendClient=Trace \
  Logging__LogLevel__SlimFaas.Database.SlimDataService=Trace \
  Logging__LogLevel__SlimData.SlimPersistentState=Trace \
  python3 .bin/run-platform-workload.py --suite http --runtime "$RUNTIME" \
  --benchmark "$D" --memorylab "$MEMORYLAB" --source-commit "$SOURCE_COMMIT" \
  --duration 1 --warmup 1 --repetitions 2 --payload-bytes 4096 --concurrency 1 \
  --ordinal "$ORDINAL" --output "$OUTPUT"
```

Match 202 journal entries within each fixed load window by queue element ID. Resolve each reservation and enqueue to its operation ID and committed batch. Verify the operation kind, sequence, producer, batch ID, term, ordered indexes, worker generation, try and transport outcome. The application timestamps come from the runtime logs on the same host. They have no independent cross-machine clock calibration.

| Input | SHA-256 |
| --- | --- |
| Reference runtime | `d53bfcdcd7e65907064c296db8c48b447f8e542dc7afd2e96197c61a3726073f` |
| Previous runtime | `abce9ffcc94793df4643dc682f0705a9f8d19ddbcd4e5cac9eb787bf2396f3ea` |
| Updated runtime | `a36dac8d3fa7e98ff14dce40a1c5497bff8106b44c0f420d98a11390fbade8fe` |
| Matched trace driver | `c0e64062b3c1d424cc2852fece1890c91e972aaed885ca159374d7f31256771c` |
| Before/after trace and both normal profiles, driver | `01c231ff5d303289d0a45ae9d9fd17d289481adb6ce9a4294fff14bc44048d4d` |
| Workload controller | `f66fb6a7c4e172ecbc86070c81c11a2ac24ada2e64511afe1d34134f75efd85f` |

The measurement host retains `artifacts/lts-398-dequeue-20261228/` with the four offline publications, analysis scripts, ID joins, journals and persistent state. SHA-256 verification covered 2,340 files. All campaign writers stopped. The [previous Kubernetes recovery tests](lts-qualification.md#kubernetes-recovery) ran on the earlier build. This replay covers native local HTTP only.
