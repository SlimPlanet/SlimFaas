# SlimFaas 1.0 LTS qualification on 28–29 December 2026

**Release decision — FAIL. Keep [#643](https://github.com/SlimPlanet/SlimFaas/pull/643) in draft.**
The new worker distributes real reservations fairly. The candidate passes all four long comparisons against the aligned historical build. Against the previous worker it passes all eight long steady and paced checks, but four bursts fail. Against the 0.94.0 release, six of eight short comparisons pass initially and four of eight pass on replay. The [previous 12 passing bursts](lts-dequeue.md) remain valid for those builds and runs. We did not reproduce that clean sweep.

The 17 matrices recorded **2,566,630 measured async deliveries** across both sides and all experiments, with zero missing, duplicate or failed measured requests. Of 59,357,145 journalled exchanges, 15 requests to `/metrics` had unknown outcomes. All recorded response headers were successful. Fault injection has separate accounting, including three repeated successful deliveries.

## Long profile

The four columns identify builds in chronological order. Each number is the median of per-run values. A comes from the reference side of `extended-ref`, B from the reference side of `p0`, and C and D from `extended-fast`. **Only C and D in this table share a block.** The percentages use unrounded C and D values. The controller checks individual pairs, so a median cannot turn a failed pair into a pass.

| 4 KiB, 16 clients unless indicated | A historical | B before worker | C after worker | D candidate | D vs C |
| --- | ---: | ---: | ---: | ---: | ---: |
| Sync p99, ms | 3.265 | 3.338 | 3.342 | 3.311 | -0.93% |
| Steady accepted/s | 1,123.7 | 1,124.6 | 1,120.6 | 1,124.9 | +0.38% |
| HTTP p50, ms | 13.76 | 13.80 | 13.70 | 13.72 | +0.09% |
| HTTP p95, ms | 18.59 | 18.83 | 18.68 | 18.63 | -0.30% |
| HTTP p99, ms | 24.38 | 25.57 | 24.78 | 24.53 | -1.00% |
| Arrival p99, ms | 65.86 | 64.51 | 55.24 | 52.23 | -5.44% |
| CPU ms/accepted | 2.016 | 2.009 | 2.007 | 2.014 | +0.35% |
| Peak RSS, MiB | 519.7 | 519.9 | 517.7 | 512.9 | -0.93% |
| Allocated B/accepted | 255,343 | 255,277 | 255,518 | 247,096 | -3.30% |
| Raft entries/accepted | 0.1238 | 0.1229 | 0.1240 | 0.1237 | -0.26% |
| Local wait sample, ms | 4.55 | 4.07 | 4.14 | 4.38 | +5.80% |
| Leader wait sample, ms | 3.31 | 3.61 | 3.24 | 3.54 | +9.44% |
| Drain, s | 1.487 | 1.484 | 1.418 | 1.493 | +5.27% |
| Paced HTTP p95, ms | 17.55 | 16.50 | 20.45 | 14.66 | -28.30% |
| Paced CPU ms/accepted | 41.92 | 40.36 | 41.90 | 41.94 | +0.09% |
| Burst accepted/s | 1,551.0 | 1,899.8 | 2,016.0 | 1,961.2 | -2.72% |
| Burst HTTP p95, ms | 93.04 | 62.37 | 57.99 | 59.23 | +2.14% |
| Burst arrival p95, ms | 230.29 | 140.10 | 138.08 | 144.27 | +4.48% |

Unqualified rows describe steady async traffic. HTTP measures the enqueue response. Arrival measures time to the function. Paced uses one client, burst uses 64. CPU is summed process CPU across all nodes per accepted message. Peak RSS is the maximum sampled sum of node working sets. Allocation estimates use the nearest counter samples. Local and leader waits are sampled last values. Drain measures time after load generation. [All medians and changes](final/medians.csv) include both sides of each experiment, delivery throughput, p50, p95 and p99. [Per-run results](final/http.csv) retain load, drain and completion times.

### Build identity

| Role in the files | Source | Purpose |
| --- | --- | --- |
| A · ref | `799f604499f5c5113c6f138c7901cb85a81fe40e` | Local [aligned historical reference](lts-follow-up.md#build-identity-and-replay) based on `bfa2de56` |
| B · base | `6e7be37390ee36580debb7f0d7b7ca363e3cece3` | Before speculative dequeue |
| C · fast | `741cd725a739364c57ac3bf77b61c9d6016db595` | Speculative dequeue in the original [PR](https://github.com/SlimPlanet/SlimFaas/pull/643) |
| D · final | `9e577094656d9953d6d559610287037b9206afd5` | Five signed-off changes above the previous report at `9d4af7dd` |
| stable | `cb4ccc84842293b910dd1c1a34a053b2a7247df5` | Published [0.94.0](https://github.com/SlimPlanet/SlimFaas/releases/tag/0.94.0) macOS arm64 binary |

[Build and binary hashes](final/builds.csv) include the intermediate and discarded builds. [Driver and tool hashes](final/tools.csv) identify the frozen driver, controller, MemoryLab and Linux assemblies. A through D used the same SDK 11.0.101, central package versions and Release Native AOT settings. The published release keeps its own dependencies. The Mac ran macOS 26.7.3 on arm64 with 14 CPUs and 48 GiB. See [reproduction commands](final/replay.md).

### Controller verdicts

Each block starts four fresh clusters in reference, candidate, candidate, reference order. Each candidate faces both references. The controller repeats the whole block once on disagreement. Each row keeps both blocks when repeated. A/A compares the two occurrences of each binary in time order. Replays are separate campaigns.

`compare --criteria non-regression` retains the 10% throughput and latency, 20% CPU, 10% RSS and twofold Raft limits. The four workload columns count **failed checks**, including each payload and concurrency. The pair column counts **passing comparisons**. Multiple failures can occur in one pair. No aggregate resource check failed in the rows below.

| Campaign | Builds | Pairs passing | Sync | Steady async | Paced | Burst | A/A failures | Verdict |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| `p0` | base → fast | 3/8 | 0 | 0 | 2 | 4 | 1/4 | FAIL |
| `extended-ref` | ref → final | 4/4 | 0 | 0 | 0 | 0 | 2/2 | PASS |
| `extended-fast` | fast → final | 4/8 | 0 | 0 | 0 | 4 | 2/4 | FAIL |
| `short-fast` | fast → final | 1/8 | 0 | 6 | 1 | 3 | 4/4 | FAIL |
| `short-stable` | stable → final | 6/8 | 2 | 0 | 0 | 1 | 3/4 | FAIL |
| `wide` | fast → final | 0/8 | 10 | 8 | 0 | 5 | 4/4 | FAIL |
| `big` | fast → final | 0/8 | 3 | 10 | 0 | 2 | 4/4 | FAIL |
| `confirm64` | fast → final | 0/8 | 0 | 7 | 0 | 6 | 4/4 | FAIL |
| `confirm32` | fast → final | 0/8 | 0 | 3 | 0 | 6 | 3/4 | FAIL |
| `short-nopace` | nopace → final | 2/8 | 3 | 4 | 0 | 0 | 2/4 | FAIL |
| `replay-fast` | fast → final | 3/8 | 2 | 2 | 0 | 2 | 4/4 | FAIL |
| `replay-stable` | stable → final | 4/8 | 2 | 3 | 0 | 0 | 3/4 | FAIL |

[Controller totals](final/verdicts.csv) include the five single-change experiments. [All pairs](final/comparisons.csv) show the separate guardrails. [Identical-binary comparisons](final/controls.csv) quantify repeatability. The offline reporter labels a complete observation `OBSERVED`. The matrix supplies the comparative verdict. An A/A failure limits causal attribution and leaves the release result unchanged.

The 132 roles each accepted 200 additional scaling messages at concurrency 32. All progressed from zero to one ready replica in 1.05–7.32 s and four in 4.17–10.44 s. Queues drained in 17.17–24.16 s. [Checksums, exchange counts and scaling times](final/checks.csv) cover every role.

## Where the failures occur

- **Historical worker change.** B vs C passed all eight steady sync and async comparisons and delivered 558,969 measured messages exactly once in these runs. All four block-one burst comparisons failed. All four block-two bursts passed. Paced failed once per block. C also failed against itself on burst in block one.
- **Earlier outlier.** The earlier [66.41 ms async p99](lts-dequeue.md) did not recur at 16 clients in the long comparison. It occurred in a role with a 2.370 ms direct and a 3.948 ms gateway sync p99 in different time windows. [Reconstructed counters](final/prior-windows.csv) show 1,111 ms aggregate GC pause time across the three processes, about 254,585 allocated bytes per accepted message, a sampled thread-pool backlog of at most one and no observed leadership change. Those samples supply no compelling GC or election explanation. Historical host counters are unavailable. A runtime or host cause for that individual event remains **INCONCLUSIVE**.
- **Normalization.** In `short-stable` block one, A1 vs B3, raw sync p99 dropped from 3.323 to 3.273 ms. Direct p99 fell from 1.758 to 1.414 ms. The difference rose from 1.565 to 1.859 ms, a reported 18.78% regression. Subtracting percentiles from separate windows cannot recover a per-request overhead distribution. [Raw and normalized p50, p95 and p99](final/normalization.csv) keep the official failure visible. The same candidate also lost 11.91% burst throughput against A4.
- **Short profile.** Against C, three first-block burst checks and four second-block 2 MiB steady async arrival checks failed. The complete repeat campaign still failed five pairs. Its 4 KiB async p99 median rose 8.55% while the 2 MiB median fell 4.40%. Against stable, the repeat passed every burst and paced check and failed on sync or steady async. Two stable campaigns together passed 10 of 16 pairs.
- **Load sensitivity.** At 4 KiB and 64 clients the 3 s steady async HTTP p99 rose 36.8%. In a separate 12 s run it rose 11.48% (83.18 to 92.73 ms), while throughput changed −0.37% and arrival p99 improved 6.08%. Seven of eight steady async checks still failed. The four same-binary controls also failed at least one check. At 2 MiB and 32 clients the initial −8.6% throughput and +16.5% HTTP p99 moved to +3.70% and −0.49% in the 12 s run. Three of eight steady comparisons still failed there. The 64-client tail remains a release risk. Its size and sign vary within a build.
- **Machine and replication.** [1,516 workload windows](final/windows.csv) join process and host CPU, disk activity, GC, contention, thread pools, WAL, snapshots and sampled batch and Raft counters. No sampled swap use, elevated memory pressure, thermal warning, missing lease or lease-holder change was observed. A one-second observer can miss short events. Disk time is the change in total service time divided by completed operations. The OS reported zero in the separate latency counter. WAL resets and snapshot gauges give indirect evidence of compaction. There is no independent per-compaction trace. Last-value samples cannot associate an individual request's tail with a particular replication, pause or disk write.

## Worker fairness

On C, a call for four proposed destinations advanced the rotation four times even if SlimData returned two messages. With four idle pods, two visible messages and 400 cycles the actual HTTP counts were **0, 400, 400, 0**. Six of nine focused checks failed on the old code. With [2717eca3](https://github.com/SlimPlanet/SlimFaas/commit/2717eca373f89b01479e232f8f7a18597e020948) the counts are **200 per pod**. Strict and metrics cases went from 120, 0, 0 to 40 each.

The worker now advances per-function rotation after the last committed reservation. Empty proposals leave it in place. The speculative limit introduced in C remains bounded by free slots. The [integration tests](../../../tests/SlimFaas.Tests/HttpAdmissionGatewayTests.cs) apply the real queue interpreter, dispatch through the HTTP client to a recording handler and match each destination to the committed ID. They cover 2, 3, 4, 5 and 8 pods, partial fills, concurrent arrivals, occupancy, replacement and capacity changes. Network delivery to real workers was checked separately in the admission runs.

`fair-iso` passed zero of eight pairs. All four A/A controls failed. Median steady throughput moved from 1,138 to 1,123/s. Retain the correctness fix. Its independent performance effect remains inconclusive.

## Batching and Raft

`bf1efc13` removes the repeated minimum search. The prior comparison of two absent deadlines triggered the same scan as equal deadlines. A monotone list drops dominated values from the tail, retains ties and compacts a consumed prefix only when at least half the list is dead. Each stored deadline contributes amortized constant work. Space grows with the queue's high-water mark, bounded by configured queue capacity where present. Items without deadlines add no entries. A single full rescan after each small batch would still revisit a long backlog repeatedly.

The handler drains a FIFO prefix under one lock, respecting count and byte limits. The external timing provider already owns its arrival history. The tests compare the earliest value against a full-scan oracle and cover partial drains, cancellation, arrivals, wake-up and disposal.

| 4,096 queued items | Earlier visits | New removals or moves | Earlier lock time | New lock time |
| --- | ---: | ---: | ---: | ---: |
| Increasing | 8,386,560 | 4,095 | 42.752 ms | 0.109 ms |
| Equal | 8,386,560 | 4,095 | 42.955 ms | 0.107 ms |
| Unordered | 116,910 | 4,092 | 0.820 ms | 0.117 ms |
| Absent | 8,386,560 | 0 | 42.583 ms | 0.095 ms |
| Mixed | 59,480 | 2,044 | 0.540 ms | 0.111 ms |

These are instrumented managed measurements with tiering disabled. Counters and timestamps add cost, especially to earlier scans. Increasing-deadline fill and drain took 44.99 vs 1.87 ms. With normal tiering the same lock times were 9.47 vs 0.33 ms. The two [tiered](final/micro-summary.csv) and [steady JIT](final/steady-micro-summary.csv) series cover 1, 16, 64, 128, 256, 512, 1,000 and 4,096. Native HTTP at typical depths has a smaller effect. `batch-iso` went from 1,129 to 1,136 steady async accepts/s and 24.99 to 24.74 ms p99. Three of eight pairs passed.

**Discarded leader timing change.** `coord-iso` deducted elapsed queue time from the 2 ms coalescing delay and skipped the remaining delay at capacity. Median steady HTTP p99 fell from 25.39 to 23.33 ms, but burst Raft entries per 1,000 rose from 46 to 65.5 and CPU rose from 1.45 to 1.53 ms/message. Three of eight pairs passed. We retained the original delay. `cd0414d0` fixes a separate shutdown bug. Disposing during the delay could strand the already removed head request. The regression test timed out after five seconds on the old coordinator. All 21 targeted checks passed once the head stayed in the channel until the wait completed.

**Paced traffic.** The [per-node series](final/tiers.csv) show why accepted requests/s alone misdescribes load. A long-lived Local TCP connection can place pushes on the leader alongside pops and callbacks. In `p0` a leader handling pushes saw about 26 local mutations/s, about 1,770 deadline flushes and roughly 19–20 ms HTTP p95. With a busy follower at about 8.5 mutations/s the leader saw about 18.6/s and 1,140 flushes. HTTP p95 was about 14 ms. Both patterns occurred on both builds. The sampled leader generally switched once from low to medium, with no evidence of repeated threshold oscillation.

`47c6e167` lets an isolated queue push set an immediate FIFO deadline in the medium tier when the fast path and latency deadlines are enabled. It reuses the configured low-load rate, 10/s by default. The overall 5 ms ceiling, high-load behavior and Raft commit remain unchanged. The leader's other mutations no longer determine whether a slow producer can coalesce with another push. In `pace-iso` all eight paced checks passed and six bursts failed. Against D with only this change removed (`short-nopace`), all eight burst and all eight paced checks passed. Median paced HTTP p95 fell from 19.12 to 15.42 ms. Six overall pairs still failed on sync or steady async. In `extended-fast` a leader near 27 mutations/s recorded 14.37 and 14.64 ms p95 on D. The effect on latency is reproducible. Sustained CPU savings are unproven.

## SlimData queue storage and replay

`9e577094` builds the existing ID, ordinal and ready indexes for a consecutive run of new messages. It avoids temporary lists and shares identical immutable retry data only with the preceding insertion in the same run. A different operation ends the run. The state machine publishes the updated view before a following pop. An already captured view remains immutable.

| Applying 16 pushes with identical retry policy | Allocated bytes | Elapsed µs | CPU µs |
| --- | ---: | ---: | ---: |
| Previous | 38,632 | 15.619 | 16.165 |
| Direct conversion | 33,593 | 11.912 | 12.247 |
| Plus index builders | 21,928 | 9.785 | 10.060 |
| Plus adjacent retry sharing | 17,664 | 6.118 | 6.368 |

At 512 identical pushes the steady JIT series fell from 1,623,352 to 503,408 bytes and 728 to 258 µs. With alternating policies the first tiered run **regressed** from 1,099 to 1,888 µs. The repeated steady JIT series measured 700 vs 400 µs. A single message uses the direct insertion path (3,232 vs 2,960 bytes). `push-iso` reduced sampled steady allocation from 255,032 to 252,527 B/message at 1,130 vs 1,128 accepts/s. Just one of eight HTTP pairs passed. These results establish a local allocation benefit. The full request path spends most of its time elsewhere.

The existing active, timeout, retry, transaction, pod and protected-return indexes support distinct lookups. Empty immutable roots are already shared. Full iteration remains in snapshot capture/restore and some active-reservation views. We found no evidence justifying another index, lazy reconstruction, broad retry caching, forced GC, premature disposal of old views or changes to snapshot cadence. [#615](https://github.com/SlimPlanet/SlimFaas/issues/615) remains open.

The [composite-entry test](../../../tests/SlimData.Tests/SlimDataCommandBatchTests.cs) places four pushes and a two-target pop from another producer in a single serialized Raft entry. It checks FIFO order, reservations, payloads, attempt counts, retry sets, bytes and the remaining two ready IDs on two independent applications. After binary snapshot restoration it replays the same command and verifies duplicate responses with unchanged state. Existing single-request push/pop/callback, DLQ, stream and transaction tests also ran. The earlier 110 same-entry deliveries motivate this check. They are not additional measurements here.

## Cold connections and the first burst

A separate instrumented copy of the driver ran C, D, D, C. Each role preserved the first burst after 600 paced messages, then sent eight more 1,000-message bursts at concurrency 64. Each cold pool opened 64 connections. The 64-way `/ready` preheat and subsequent reuse required zero additional connections during load. Ordering is by send invocation. The first 64 are a cohort, not a simultaneous barrier.

| D, median per-run p95 in ms | HTTP | Arrival | First 64 HTTP | Next 936 HTTP |
| --- | ---: | ---: | ---: | ---: |
| Gateway after paced traffic | 98.40 | 203.87 | 64.81 | 97.52 |
| Gateway, new pool | 60.83 | 108.93 | 66.22 | 34.47 |
| Gateway, reused | 40.01 | 115.64 | 44.22 | 37.24 |
| Gateway, preheated | 49.03 | 100.60 | 52.91 | 36.86 |
| Gateway, reused after preheat | 46.83 | 113.09 | 53.97 | 42.85 |
| Node 0, new pool | 47.88 | 104.51 | 49.55 | 36.67 |
| Node 0, reused | 44.42 | 134.48 | 33.33 | 44.67 |
| Node 0, preheated | 44.67 | 128.24 | 40.89 | 38.06 |
| Node 0, reused after preheat | 36.46 | 115.37 | 35.42 | 36.14 |

C also showed a slow post-paced burst (88.86 ms HTTP and 195.86 ms arrival). The client's 30 s idle expiry can retire unused sockets during a roughly 67–70 s paced phase. We did not instrument the original pool's connect count. New connections explain part of the front-end delay in later bursts. They cannot explain the slow remaining 936 requests by themselves. Server state and test order remain confounded. Direct-node runs always came later. [All 36 bursts](final/pools.csv) are diagnostics. The generic offline report flags extra repetitions because its settings describe one original burst. These runs carry no release verdict. All official first bursts remain in the matrices.

## HTTP admission

Three gateways and three Fibonacci workers ran balanced GET, chat POST, SSE and async enqueue traffic at concurrency 32. The original matrix used 60,000 requests per Local role and 12,000 per other role. A second Metrics block repeated the four roles. The 432,000 measured requests had **zero 503s and zero other failures**. All 108,000 enqueues matched one completed receipt by ID, payload length and SHA-256. The receipt counts describe actual async destinations. They do not measure the sync split.

| Mode | A → D requests/s | A → D p99 ms | A → D streaming TTFB p99 ms | D CPU ms/success | D peak MiB |
| --- | ---: | ---: | ---: | ---: | ---: |
| Default | 895 → 895 | 67.52 → 66.66 | 19.95 → 17.33 | 2.175 | 470 |
| Local | 813 → 822 | 134.71 → 125.18 | 100.53 → 94.66 | 2.137 | 549 |
| Strict | 294 → 285 | 772.91 → 819.39 | 774.87 → 820.70 | 4.231 | 388 |
| Local with async metrics | 806 → 691 | 116.13 → 92.76 | 75.09 → 46.09 | 2.580 | 473 |

Medians include both Metrics blocks. The first block measured 538 and 825 requests/s on A versus 562 and 578 on D. The repeat measured 802 and 809 versus 804 and 863. The pooled median difference is adverse and cause remains **INCONCLUSIVE**. Strict streaming tails also warrant attention. The mixed driver reports TTFB for SSE and chat. The route files include first-byte timing separately for each route. The combined offline export grouped both Local policies under the same name and flagged duplicate repetitions. Re-exporting the same files by policy produced 16 observations with no gaps.

[Admission roles](final/mixed-admission.csv) · [Routes](final/mixed-routes.csv) · [Metrics repeat](final/mixed-recheck-admission.csv) · [Repeated routes](final/mixed-recheck-routes.csv)

## Memory after drain

One persistent three-node Strict cluster used the default 500-entry or 32 MiB snapshot triggers. Each of ten rounds filled to 1,000, 5,500 and 10,000 messages in that order. The receiver stayed gated until all nodes reached depth. All 165,000 messages had one start and one completion, matching IDs and 128-byte payload digests. All replicas returned to zero after each drain with unchanged process identities.

| Depth | Median drain s | Median peak MiB | RSS at 15 s, MiB | RSS at 60 s, MiB | Managed heap at 60 s, MiB |
| --- | ---: | ---: | ---: | ---: | ---: |
| Initial idle | — | 352 | 329 | 352 | 63 |
| 1,000 | 4.94 | 547 | 547 | 544 | 117 |
| 5,500 | 10.10 | 561 | 548 | 544 | 129 |
| 10,000 | 15.22 | 567 | 557 | 552 | 140 |

At cycles 3, 15 and 30, post-rest RSS was 533, 567 and 562 MiB. Resident mapped files were 9.8, 10.8 and 9.5 MiB. Resident `VM_ALLOCATE` was 260, 290 and 284 MiB. The elevated steady footprint outlasted the backlog. This run cannot attribute it mainly to mapped files or establish a leak. Heap turnover, allocator retention and snapshot timing need separate attribution. No forced collections were requested.

Linux arm64 repeated one idle baseline and three depths under a shared 2 GiB cgroup including the driver and fixture. The tool container used byte-verified production application files. No OOM kill occurred. At 10,000 messages, peak node RSS was 582 MiB, drain took 15.18 s, and cgroup usage after 60 s was 590 MiB. This is a capacity check. The release RSS comparison comes from the matched HTTP pairs.

[Mac cycles](final/depths-cycles.csv) · [Idle samples](final/depths-retention.csv) · [Linux cycles](final/linux-depths-cycles.csv) · [Linux idle](final/linux-depths-retention.csv)

## Failures, retries and recovery

All 3,110 Release tests passed locally, including 550 SlimData and 2,380 SlimFaas tests. Native local validation accepted the three-node manifest. GitHub's Ubuntu and Windows three-node jobs passed on the code commit. Both conditional recovery jobs were skipped. DCO and license compliance passed.

| Environment | Suspensions passed | Confirmed | Unknown | Missing confirmed | Async or stream IDs verified | ID/function pairs with two successes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Native local | 9/9 | 301 | 16 | 0 | 62 | 0 |
| Kubernetes normal | 9/9 | 245 | 3 | 0 | 50 | 2 |
| Kubernetes endurance | 6/6 | 595 | 118 | 0 | 126 | 1 |

The normal campaigns suspended a follower, leader and quorum for 1, 5 and 10 seconds. Endurance used 30 and 60 seconds. Each campaign also killed three processes and restarted all replicas with their original data. Payload lengths and hashes matched all confirmed async and stream deliveries. No Job ran twice. Native local had one rejected request. Of 16 unknowns, one executed, four keys were absent at final observation and eleven remain unresolved.

An isolated four-node kind cluster ran three anti-affined replicas using the unmodified production Dockerfile's arm64 image, ID `1dedef8f8080a7fced2abb87ac7f6f9fa13fdac679e0c7d3cbbd99ee6658afea`. ARM64 publishes trimmed managed code. The controller and fault agents used a separate tools image. The chaos harness deliberately exercises frequent snapshot restoration with 50 entries or 8 MiB. Product and memory-test defaults remain unchanged. Each runtime had a 1 GiB limit. Both sets of volumes and the exported evidence were retained. All four owned kind nodes are stopped.

Of 121 uncertain Kubernetes operations, eight executed, two Jobs ran, five writes were committed on all nodes, 37 keys were absent at final observation and 69 remain unresolved. One stream ID during a 10 s quorum suspension and two async IDs during crash restarts each had two successful receipts. The async retries reused their element IDs. The stream had two element IDs. This is consistent with at-least-once delivery after interruption. Consumers still need idempotence. It cannot establish exactly-once behavior or prove unchanged fault probabilities. Both runs lack three runtime log instances. The harness recovery verdict is PASS, and complete log coverage and comparative fault behavior are **INCONCLUSIVE**.

[Native accounting](final/local.csv) · [Local suspensions](final/local-interruptions.csv) · [Local unknowns](final/local-unknowns.csv) · [Cluster accounting](final/kubernetes.csv) · [Suspensions](final/interruptions.csv) · [Unknowns](final/unknowns.csv) · [Repeated successes](final/repeats.csv)

## Disposition

Keep [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) and [#615](https://github.com/SlimPlanet/SlimFaas/issues/615) open. The next investigation should correlate per-request enqueue and replication timestamps with the 64-client tail, randomize pool order in a separate diagnostic and retain all crash log generations. The current data support the fairness and shutdown fixes and the lower mutation allocation cost. They do not qualify this branch for 1.0 LTS.
