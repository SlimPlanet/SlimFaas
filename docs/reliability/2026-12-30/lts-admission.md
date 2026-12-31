# Async admission, Files and WAL qualification on ARM64

30–31 December 2026 · [#643](https://github.com/SlimPlanet/SlimFaas/pull/643) · [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) · [#615](https://github.com/SlimPlanet/SlimFaas/issues/615)

**Keep the new admission budgets opt-in. Keep the current WAL default.**
Under a controlled pause, the queue budget limited backlog and the independent
Files budget limited retained bodies. Both recovered on their own. Refusals
reduced useful throughput. A/A controls, long-run scheduling delays and
incomplete recovery coverage still block a general LTS or 64 KiB recommendation.

[Replay commands, build identities and incomplete attempts](admission/REPLAY.md) ·
[Operator settings](../../async-functions.md#optional-admission-budgets) ·
[Prior native-page comparisons](lts-platform.md)

## What ran where

The starting head `78a23b2b` had the same runtime as the measured `4e63871b`.
The official reproduction used the frozen build. `dfd0bfd1` added both budgets
and supplied the extended comparisons with both disabled. `00cd437e` fixed
initial readiness. `74abd232` fixed recovery and supplied the six final
fixed-rate runs and two final local fault runs. Earlier experiments retain
their own revision. All volumes started empty except explicit restart and
restore tests. No migration, flush, snapshot policy or official criteria changed.

One 14-core M4 Pro, 48 GiB, macOS 26.7.3, APFS, 16 KiB pages, native AOT,
.NET SDK 11.0.101. Podman and kind shared its SSD through a sparse Apple HV
Fedora VM with 7 CPUs, 15 GiB, XFS and 4 KiB pages. Linux used the trimmed
managed .NET 11 linux-musl-arm64 runtime. Podman had 6 CPUs and 8 GiB for
the role. kind 0.33 ran Kubernetes 1.37 with one control plane and three
workers in this VM, 1 GiB per runtime, nominal 2 GiB hostPath PVs and a
2 GiB driver. A hostPath capacity declaration does not isolate storage.
No dedicated slow disk, external generator or independent hosts were available.

Medians of role averages for the first order of `large64`. CPU is in cores,
host reads/writes are IOPS, MiB/s and mean ms per operation. Node order is
first observation. Host residual excludes the VM on Linux. See
[resource samples by role](admission/resources.csv) for peak RSS, VM device
times, per-process Linux I/O and memory stalls.

| Platform | Driver / target | Three replicas | Rest of host | Reads | Writes | Direct / async, 2 MiB requests/s, c=1 |
| --- | --- | --- | ---: | --- | --- | --- |
| macOS | 0.38 / 1.72 | 0.40 / 0.70 / 0.45 | 3.44 | 248 / 2.45 / 0.08 | 1057 / 89.72 / 0.05 | 383 / 43 |
| Podman | 0.16 / 1.02 | 0.34 / 0.42 / 0.34 | 1.55 | 38 / 0.58 / 0.27 | 1135 / 107.50 / 0.10 | 901 / 27 |
| kind | 0.13 / 0.82 | 0.34 / 0.31 / 0.39 | 1.46 | 34 / 0.56 / 0.18 | 1125 / 96.07 / 0.07 | 856 / 44 |

VM write times were 0.45 and 0.32 ms with little memory PSI. The direct
control shows headroom in isolation. Shared cores, cache, storage and
scheduling still confound tail attribution. Device averages cannot assign
physical bytes to a body or rule out brief stalls.

## New submissions on three gateways

[Final intake rows](admission/intake.csv) use `fixedoff`, `fixedq`, `fixedf`,
`fixedboth` (native 16 KiB), then `fixed64` and `fixed32` (both budgets).
Each rotated over three gateways. Across **24,960** submissions, **18,486**
returned 202 with an element ID. All matched destination ID, length and
SHA-256 once. **6,474** returned 429 with Retry-After, all during overload,
with zero destination receipts. Zero 503s, unknown outcomes or body errors.
One departure was at least one slot late. All **1,872** nominal requests
were accepted. At 2 MiB and 6/s, HTTP p99 in ms at 1 / 4 / 16 clients was
45.27 / 38.60 / 38.08 with budgets off and 41.40 / 47.15 / 38.56 with both.
Each of those short cells contains just 24 requests.

After two seconds the hot consumer slowed by 200 ms, then held work until
second 12. Its 16 delivery slots could fill. The split stage kept a separate
healthy function running. The mix sent both sizes to the same hot function.
Queue limits were 160 messages and 786,432 value bytes per function. Files
allowed 32 MiB per instance and required 20 GiB free. Recovery used 75%.

| 16 KiB WAL | Hot 202 / 1620 | Healthy 202 / 180 | 2 MiB 202 / 128 | Peak files across replicas, MiB | Mixed 4 KiB 202 / 1824 | Mixed 2 MiB 202 / 96 | Sampled mixed queue peak |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Off | 1620 | 180 | 128 | 390 | 1824 | 96 | 721 |
| Queue | 981 | 180 | 128 | 384 | 947 | 50 | 162 |
| Files | 1620 | 180 | 78 | 96 | 1824 | 57 | 954 |
| Both | 985 | 180 | 78 | 96 | 944 | 50 | 161 |

The 2 MiB stage offered 8/s for 16 s. With both budgets, 48 local copies
peaked at 32 MiB per replica, down from 195 copies and 130 MiB. There were
50 refusals and 31 new acceptances after recovery. Verified throughput
including drain fell from 7.68 to 4.47 messages/s (15.35 to 8.94 MiB/s),
drain rose from 0.77 to 1.54 s and accepted HTTP p99 from 47.72 to 92.90 ms.
In the 95/5 mix at 120/s, small/large p99 changed from 24/45 to 19/102 ms.
Verified rates changed from 108.73/5.72 to 56.27/2.98 messages/s.
The healthy function kept all receipts. Files alone admitted every small
request. The queue budget covers both sizes on a shared function.

[Budget samples](admission/budgets.csv) show up to two extra messages
with queue-only and one with both on this final 16 KiB run. Sampled view
ages reached about 250 ms. Applied state plus local reservations gives
an approximate limit. Other gateways, replication, in-flight work and
unknown lengths can overshoot. No decision enters Raft Apply or batch
transport. Internal retries, repair and settlement can make progress.

A readiness race initially produced twelve 503s before the first Raft sample.
Later, `finalboth` at 24.15 GiB free stayed closed with zero retained bytes
after a Files pause. All 96 subsequent large mixed requests were refused.
Recovery incorrectly required 25 GiB even though the disk floor never
tripped. Each pause now waits for its own low watermark and every new
reservation rechecks both limits. The final runs recovered below 25 GiB.

## First slowdown and snapshots

The separate instrumented `dfd0bfd1` runs record each applied change.
[Timeline](admission/timeline.csv) and [stock](admission/stock.csv) show
120 starts/s throughout the unprotected mix. Confirmations fell from 118
in second 1 to 62 in second 2, then zero in seconds 4–11 with all 16 slots
occupied. They recovered to 347 and 411 in seconds 12 and 13. The deliberate
consumer pause came first. Continued admission amplified the backlog.
Peak stock fell from 1,075 to 162 (4,601,725 to 693,958 value bytes) with
both budgets. Oldest age still reached 8.98 s. GC pauses totaled 68.5
and 39.6 ms respectively with zero recorded lease changes. Coarser samples
on the final binary miss brief peaks.

Across replicas, 12 unprotected mixed-stage snapshots spent 30.79 ms
serializing, 184.59 ms synchronizing and 56.37 ms publishing (11/68/21%).
Waits for the previous snapshot totaled 132.79 ms, maximum 30.26 ms, and
can overlap those phases. Raft replication p50/p99 was 1.04/8.43 ms.
The small reproduction did not establish the trigger of the earlier
498,174-item backlog and >2.1 GiB snapshots per replica. No evidence
justified changing snapshot thresholds or durability.


## Where 2 MiB requests spend time

The default threshold was 1,048,576 bytes. At one client, median HTTP time
at threshold −1, exact and +1 was 64.04, 62.39 and 23.77 ms. Moving the
same exact-size input to Files with a diagnostic 512 KiB threshold gave
22.04 ms. These are short path comparisons. With ample budgets `edgeok`
accepted all 135 known and streamed requests. A 768 KiB value budget
refused 45 inline submissions. A 32 MiB Files budget refused all 15
unknown-length offloads with a 256 MiB reservation, then admitted 120/120
inline requests.

`InitCustomRequest` probes unknown bodies. `FileAdmissionService` prepares
the local body and metadata before `CommitQueueAsync`. `ClusterFileSync`
shares a per-instance `KeyedAsyncLock` transfer budget between writes and
pulls. Effective `SlimData__Files__` settings were `MaxInFlightBytes=268435456`,
`MaxPendingTransfers=128`, `QueueWaitTimeoutSeconds=30`,
`UnknownLengthReservationBytes=268435456`, `DropPageCache=true`,
`DurableWrites=false` and `RequiredDurableCopies=0` outside copy tests.
One oversize transfer can proceed alone. The transfer lease ends before
remote confirmation. This leaves throughput and retention independent.

| 2 MiB diagnostic | Actual starts/s | HTTP p50 / p95 / p99 ms | Verified messages/s | Useful MiB/s | Drain s |
| --- | ---: | --- | ---: | ---: | ---: |
| Baseline c=1 | 20 | 20.69 / 25.29 / 31.59 | 17.40 | 34.79 | 0.77 |
| Baseline c=4 | 20 | 22.36 / 25.44 / 27.24 | 19.12 | 38.24 | 0.26 |
| Baseline c=16 | 20 | 22.52 / 26.22 / 27.13 | 15.99 | 31.99 | 1.28 |
| Baseline c=16 | 50 | 21.45 / 23.46 / 29.85 | 43.32 | 86.64 | 0.77 |
| Files c=16 | 50 | 24.89 / 29.51 / 35.49 | 43.27 | 86.55 | 0.77 |

`step` and `stepf` use probes on `4e63871b` and `dfd0bfd1` respectively.
All offers reached these five-second plateaus. At 50/s, 49.8 HTTP accepts/s
were observed before the deadline. The rest completed during drain.
At one client and 20/s, median ms from send to 202, arrival, read start,
read end and worker confirmation were 20.69, 29.65, 29.65, 32.78 and 41.43.
Direct 50/s delivered 100 MiB/s during the plateau. Target SHA work took
0.85 ms median and 1.68 ms p99. Direct HTTP p99 was 7.43 ms with SHA
and 7.70 ms without. This short control cannot resolve the marginal cost.

[Stage timings](admission/costs.csv) at 20/s with one client show median ms
of 0.002 for transfer acquisition, 5.15 for local save, 0.54 for announcement,
9.22 for metadata, 4.23 for queue commit, 1.08 for recovery before dispatch
and 0.79 for cleanup. Across replicas, hashing and writing 100 replicated
bodies took 244.76 and 129.76 ms summed. The default durable file flush
was inactive. Some spans nest. Peak observed PUT reservations were 2 MiB
and exclude pulls. No acquisition timeout or reproducible transfer bottleneck
justified another throttle or a change to the shared budget.

[Copy checks](admission/copies.csv) used durable writes and separate storage
identities on this SSD. After the readiness fix, 0 / 1 / 2 required copies
each delivered 12/12 verified bodies at median HTTP 47.57 / 66.19 / 92.81 ms.
With only one identity available, requiring two gave 24 unavailable responses
kept as uncertain. Multiple directories do not establish failure independence.

## WAL and regression gates

Official closed-loop runs used the original repetitive payload and
`non-regression` criteria. `large64` tested steady 2 MiB at 1 and 16 clients.
The 1,000-message burst at 64 clients and paced case still used 4 KiB.
The reversed order swaps which size is scored as the candidate.
[Checks](admission/checks.csv) · [roles](admission/roles.csv) · [scale](admission/scale.csv)

| Runtime and case | KiB order | Passed cross-pairs | Passed A/A | Official result |
| --- | --- | ---: | ---: | --- |
| Frozen macOS large | 16→64 | 4/4 | 0/2 | PASS |
| Frozen macOS large | 64→16 | 0/8 | 0/4 | FAIL |
| Frozen Podman large | 16→64 | 2/8 | 0/4 | FAIL |
| Frozen Podman large | 64→16 | 0/8 | 2/4 | FAIL |
| Frozen kind large | 16→64 | 0/8 | 0/4 | FAIL |
| Frozen kind large | 64→16 | 0/4 | 0/2 | INCOMPLETE |
| dfd0bfd1 macOS long, 60 s | 16→64 | 4/4 | 2/2 | PASS |
| dfd0bfd1 macOS wide, 1/32/64/128 | 16→64 | 0/4 | 1/2 | FAIL |
| dfd0bfd1 macOS large | 16→64 | 2/8 | 0/4 | FAIL |

Completed async roles reconciled IDs without missing or duplicate receipts.
These checks do not prove byte integrity. Even at one client the last large
comparison ranged from about 29–68 ms p99 at 16 KiB and 28–50 ms at 64 KiB.
The controls prevent causal attribution to WAL size or disk saturation.
With both budgets on the final build and 32 / 64 KiB, the paused 2 MiB
stage accepted 78/128 in both cases. Mixed large HTTP p99 was 99 / 47 ms
versus 102 ms at 16 KiB, one short observation each.

All 16 [mixed HTTP roles](admission/admission.csv) in Default, Local, Strict
and Metrics passed receipt checks. Metrics SSE first-byte p99 was 96 / 203 /
178 / 220 ms at 16 / 64 / 64 / 16 KiB. The slowest result repeated at
the original size. The separate [HTTP journal control](admission/journal/rates.csv)
at 1,900/s and 64 KiB gave HTTP p99 of 21.71 / 24.11 / 21.66 / 22.05 ms
with tracing on / off / off / on. Neither test isolated a repeatable cause.

### Fixed offers at 4 KiB only

At 64 KiB WAL the [macOS](admission/endurance/rates.csv) and
[Podman](admission/linux/rates.csv) series used `dfd0bfd1` with budgets off.
Short 500, 1,000 and 1,900/s steps preceded each endurance series.
Each platform reconciled 1.14 million and 3.42 million IDs over 10 and
30 minutes respectively, without missing or duplicate receipts.

| Platform, min | Sent/s | HTTP/s | Delivered/s incl. drain | Departure lag p99 / max ms | Arrival p99 ms | Peak outstanding |
| --- | ---: | ---: | ---: | --- | ---: | ---: |
| macOS 10 | 1899.99 | 1899.96 | 1896.67 | 518 / 2963 | 1594 | 8750 |
| macOS 30 | 1900.00 | 1899.99 | 1897.87 | 334 / 4933 | 919 | 11334 |
| Podman 10 | 1900.00 | 1899.92 | 1895.97 | 2478 / 5781 | 2452 | 14278 |
| Podman 30 | 1900.00 | 1899.95 | 1897.76 | 690 / 3957 | 1039 | 9421 |

[Peer delay](admission/rates.csv) on kind affected only test pod pairs.
With 0 / 0.5 / 1 / 2 / 5 ms added per direction, measured RTT was
0.104 / 1.331 / 2.354 / 4.490 / 10.990 ms. At 1,900/s the generator
sent 1900 / 1900 / **1792** / 1900 / 1900 per second. HTTP completions/s
were 1896 / 1898 / 1785 / 1893 / 1891 and arrival p99 was 1273 / 66 /
1255 / 137 / 1089 ms. The 1 ms role also missed 500/s (494/s).
All 144,000 IDs across both steps reconciled. Scheduling stalls and
nonmonotonic tails rule out an RTT-only explanation. See [traffic](admission/pod-traffic.csv)
and [progress](admission/progress.csv). No stable basis for 2,500 or 3,000/s.

### Recovery and decision

[Fault ledger](admission/recovery.csv) includes earlier Files and retry tests.
On `74abd232`, three local replicas with 16 / 64 KiB survived 1 and 5 second
follower, leader and quorum outages, crashes, replay, offline restore and
a fresh replacement follower. The fault fixture accelerated snapshots
to 50 entries or 8 MiB. All 25 / 24 async 202s matched by ID and SHA.
Of 15 / 13 uncertain operations, 4 / 2 were async and none of those were
seen at the target. No successful redelivery was observed, excluding
deliberate failing attempts. Linux partition checks on `dfd0bfd1` used a
nested network namespace in an offline container. Native 4 and explicit
64 KiB each matched 7/7 async receipts, with three uncertain operations
overall per size. Delivery remains at least once.

Keep existing markers, reject invalid markers and preserve historical
unmarked volumes. The native page policy and current Windows behavior
remain unchanged. Before choosing 64 KiB even for fresh volumes, require
stable repeated controls, sustained starts without large catch-up bursts,
and equivalent fault and endurance results on independent Linux hosts
with the final runtime. These are single-machine results.
