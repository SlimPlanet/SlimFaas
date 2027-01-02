# One million queued messages with standard snapshots

31 December 2026 · [PR #643](https://github.com/SlimPlanet/SlimFaas/pull/643) · [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) · [#615](https://github.com/SlimPlanet/SlimFaas/issues/615)

**Capacity and integrity passed on one Mac.** With standard snapshots, all
three replicas simultaneously held 1,000,000 ready messages of 128 bytes in
one queue. Each reported zero in flight and zero retrying. All three showed
the same counts again after a complete restart. Each of six independent runs
reconciled a million unique HTTP 202 responses with a million unique receipts
by request ID, element ID, size and SHA-256. All six ended with three empty
queues, no remaining Files bodies, zero losses, duplicates or corruptions.

**Keep A for LTS.** B gave the shortest drain twice. Its narrower change
makes it the next candidate for repeated testing on independent disks, Linux
and Kubernetes. C saved writes during fill. Its extra block work slowed both
drains relative to B. The short SSE controls were unstable, so performance
qualification remains **inconclusive**. The [earlier LTS gate](../2026-12-28/lts-final.md)
remains open. A million simultaneous 4 KiB messages, independent host failures
and a sustained service rate at this depth are outside the demonstrated result.

## What ran

The starting head was `d81cfedf28b182d68fc113587ee30e96eab83abe`.
[Fixed offload](https://github.com/SlimPlanet/SlimFaas/commit/ffdd7f2d40b8f9ed6099d4e0464cd253866e1320),
[snapshot isolation](https://github.com/SlimPlanet/SlimFaas/commit/898b867b92e8aafbff1074d030c784339e19905e)
and the [shared-cluster driver](https://github.com/SlimPlanet/SlimFaas/commit/28fa15060e38aa4708f1790c373985b7ff8f4645)
preceded the freeze. All six million-message roles and 22 short controls
used the same Release driver. The controls marked old used the starting
head's Native AOT binary. [Reproduction](abc/REPLAY.md) includes the
[SHA-256 manifest](abc/SHA256SUMS), exact commands and evidence layout.

One Apple M4 Pro, 14 cores, 48 GiB, macOS 26.7.3 arm64, APFS, .NET SDK
11.0.101. Three Native AOT processes, three gateways, local functions,
load generator and sampler shared the host and one SSD. Each run started
with fresh volumes. The native unmarked WAL resolved to the verified
16,384-byte system page. Triggers remained 500 entries or 32 MiB. The
Podman VM was monitored for reserve only. There was no Linux or kind
performance run in this series. The [previous campaign](queue-depth.md)
documents separate platform evidence.

| Mode | Next command during a write | Queue encoding | Clone and compare |
|---|---|---|---|
| A, standard | Wait for the full writer task | Original | Disabled |
| B, Local benchmark only | Continue applying | Same full writer as A | Disabled |
| C, existing incremental option | Continue applying | 64 KiB queue blocks where eligible | Private copy and exact same-offset comparison |

All modes freeze one immutable root at its own term and index. The next
trigger joins the only writer. A completed file is flushed, renamed and
directory-synced before exposure through the snapshot manager. The applied
index alone cannot authorize WAL compaction. Tests pause a real writer
before flush, observe the blocked join in A and the next applied entry in
B/C, then force a second trigger. They check the unpublished path, term,
index, cross-mode reads in all six directions, interrupted local writes
and startup WAL replay. Older fixtures and interrupted transfers still run.
No changes to Raft, persistent format, retention, defaults or flushing.

## Six measured runs

One capacity run per mode followed by one mixed run per mode, serially
in A/B/C order. The producer rotated over ports 30121–30123 at concurrency
32. A reservation gate held the queue through restart. Under mixed traffic
only the measured function was gated. The restart column ends at readiness
on all three nodes. Checking the restored counts, resolving the deferred
Stream and waiting for the scheduled retry happened before measured drain.
Drain includes the wait for refreshed empty counters and Files cleanup.

| Run | Fill s | Ready s | Drain s | Accepted/s | Delivered/s | HTTP 202 p50 / p95 / p99 ms |
|---|---:|---:|---:|---:|---:|---|
| Isolated A | 398.98 | 7.08 | 1482.95 | 2506 | 674 | 11.33 / 13.58 / 20.58 |
| Isolated B | 367.68 | 6.91 | 1367.96 | 2720 | 731 | 11.08 / 13.72 / 20.55 |
| Isolated C | 368.62 | 7.93 | 1462.36 | 2713 | 684 | 11.38 / 13.92 / 20.94 |
| Mixed A | 386.98 | 7.94 | 1498.72 | 2584 | 667 | 11.18 / 13.57 / 20.53 |
| Mixed B | 365.73 | 6.87 | 1372.77 | 2734 | 728 | 11.21 / 13.70 / 20.71 |
| Mixed C | 356.20 | 7.08 | 1459.31 | 2807 | 685 | 11.05 / 13.29 / 20.59 |

[Capacity CSV](abc/capacity.csv) includes receipt p50/p95/p99 seconds from
the final release barrier using 10 ms upper-edge bins. Every body was 128
bytes. Mixed refers to concurrent traffic. [Per-phase evidence](abc/phases.csv)
records gateway, PID, mode, WAL, queue counters and resources at each barrier.

| Change | Isolated fill / drain time | Mixed fill / drain time | Isolated accepted / delivered rate | Mixed accepted / delivered rate |
|---|---|---|---|---|
| B vs A | −7.84% / −7.75% | −5.49% / −8.40% | +8.51% / +8.41% | +5.81% / +9.18% |
| C vs B | +0.25% / +6.90% | −2.61% / +6.30% | −0.25% / −6.46% | +2.68% / −5.93% |
| C vs A | −7.61% / −1.39% | −7.95% / −2.63% | +8.24% / +1.41% | +8.64% / +2.70% |

[Changes](abc/percent.csv) use 100 × (candidate/reference − 1). B saved
115.0 and 126.0 seconds of drain time relative to A. C gave back 94.4 and
86.5 seconds relative to B. These are individual observations in a fixed
order. Different background work, cache state and the number of HTTP windows
limit attribution. C against B measures the net block encoder, cloning,
reads, checks and writes together.

[Evidence digests](abc/evidence.csv) identify each local acceptance journal,
receipt journal and resource series. One receiver journal was present for
each depth run.

## What the writer did

Each pair below gives **fill / drain**. Process writes are median per node
in decimal GB from Darwin proc_pid_rusage. These counters include other
writes in that process. They cannot establish physical NAND writes, wear
or device-level amplification. CPU sums the three processes per accepted
or delivered message. RSS and managed heap are sampled maxima for a single
node. The last column is the largest simultaneous sum of node RSS.

| Run | Process writes GB | CPU ms/message | Peak RSS GB | Peak managed heap GB | Cluster RSS GB |
|---|---|---|---|---|---|
| Isolated A | 15.70 / 58.09 | 0.638 / 1.563 | 1.29 / 2.53 | 1.06 / 1.79 | 3.77 / 5.89 |
| Isolated B | 15.77 / 58.10 | 0.637 / 1.529 | 1.25 / 2.27 | 1.00 / 1.75 | 3.67 / 6.07 |
| Isolated C | 2.68 / 58.46 | 0.580 / 1.455 | 1.27 / 2.11 | 1.03 / 1.70 | 3.75 / 6.08 |
| Mixed A | 15.61 / 58.21 | 0.666 / 1.673 | 1.27 / 2.21 | 1.04 / 1.67 | 3.77 / 6.07 |
| Mixed B | 15.62 / 58.26 | 0.661 / 1.663 | 1.28 / 2.31 | 1.02 / 1.65 | 3.73 / 6.16 |
| Mixed C | 4.91 / 58.49 | 0.622 / 1.599 | 1.28 / 2.32 | 1.04 / 1.76 | 3.71 / 6.11 |

Snapshot totals below are per-node medians in seconds for each window.
Wait can overlap serialization and flush. Capture was measured separately.
Startup snapshot decoding took 4.42–4.50 s by run median. Full directories
occupied 435–448 MB per replica at the barrier, including WAL and snapshot.
[Node results](abc/nodes.csv) include allocations, head age, capture,
publication, restore, logical bytes and mean measured writer component
time. That mean excludes scheduling, clone setup and disposal. Counters
are sampled, so a publication can appear after its on-disk boundary.

| Run | Published | Serialize s | Durable flush s | Waiting s | Entries applied with writer outstanding | Incomplete joins |
|---|---|---|---|---|---|---|
| Isolated A | 65 / 251 | 31.61 / 137.24 | 4.93 / 57.57 | 25.92 / 124.21 | 0 / 0 | 54 / 218 |
| Isolated B | 65 / 251 | 28.61 / 119.79 | 3.03 / 38.51 | <0.001 / <0.001 | 2050 / 8856 | 0 / 0 |
| Isolated C | 65 / 252 | 13.13 / 157.96 | 2.53 / 58.47 | <0.001 / <0.001 | 937 / 6328 | 0 / 0 |
| Mixed A | 65 / 252 | 26.99 / 142.68 | 2.65 / 59.24 | 21.27 / 156.11 | 0 / 0 | 57 / 236 |
| Mixed B | 65 / 252 | 30.77 / 119.14 | 1.70 / 53.34 | <0.001 / <0.001 | 2326 / 9135 | 0 / 0 |
| Mixed C | 65 / 253 | 13.00 / 197.42 | 1.39 / 47.73 | <0.001 / <0.001 | 972 / 8147 | 0 / 0 |

An entry is counted at apply completion while a writer task is outstanding.
An entry may contain several operations. A and B recorded zero block
writers, clone attempts, comparisons and reuse. C had no source on each
fresh first snapshot. All subsequent observed clone attempts succeeded
on APFS. In isolated C the median node cloned 64 times during fill and
252 during drain, comparing 13.70 and 54.78 GB. It reused 12.95 GB
(91.6% of logical publication bytes) and then **zero**. Mixed C cloned
64 and 253 times, compared 13.69 and 54.85 GB, and reused 10.71 GB
(75.8%) and zero. The separate full-depth Stream checkpoint adds another
observed clone in mixed C. Offset changes as the FIFO head moves explain
why successful clones did not avoid writes during drain. The fallback
on filesystems without cloning was preserved and was not exercised here.

## Durable Streams and shared gateways

Each mode published four deterministic bodies to the same Stream while
idle, filling, full and draining. Three functions subscribed before the
first append, each limited to one concurrent attempt. At full depth the
first acknowledged, the second returned HTTP 202 and the third returned
a deliberate 500. The harness waited for independent lag 0/1/1, one
callback and one scheduled retry. Small sequential writes to a single
test key drove normal snapshot thresholds. Each published index-term
file contained the exact new body, WaitingForCallback and RetryScheduled.
The harness rechecked state after publication and restart, before ACK.

| Mode | Published index on all nodes | ACK / repeated ACK | Retry | Final lags | History retained / expired |
|---|---:|---|---|---|---|
| A | 33001 | 204 / 204 | 500 then 200 | 0 / 0 / 0 | 3 / 1 |
| B | 33001 | 204 / 204 | 500 then 200 | 0 / 0 / 0 | 3 / 1 |
| C | 33501 | 204 / 204 | 500 then 200 | 0 / 0 / 0 | 3 / 1 |

Across 36 message/subscriber pairs the independent journals recorded 39
completed HTTP attempts, including the three intentional first failures.
All bodies matched, all subscriptions processed a later message and no
successful delivery repeated. There was no unresolved publication, lease
expiry or missing confirmed delivery. Retention was exercised by length,
with the oldest body returning HTTP 410 on every member. Acknowledging an
already acknowledged attempt returned 204. This does not establish
exactly-once execution. An ambiguous attempt may still be redelivered.
See [subscriber evidence](abc/streams.csv).

The same gateways served the Fibonacci worker at three replicas. The
concurrent load alternated plain HTTP, SSE and the OpenAI-compatible chat
demo at 16 clients. Each 3,000-request window was scheduled about every
30 seconds during fill and drain. Idle and full each used 600 requests.
The driver checked every response byte, event order and final marker
(`done` or `[DONE]`). All 546,600 measured requests succeeded. There
were no 429s, 5xx responses or unexpected cuts in these HTTP windows.
The injected Stream 500s were separate. Tails below use the first actual
body read and pool samples only within the given mode, phase and route.

| Mode | Requests | SSE first byte p99 ms, idle / fill / full / drain | Chat first byte p99 ms, idle / fill / full / drain | Windows with sampled publications / active windows |
|---|---:|---|---|---|
| A | 190200 | 15.48 / 10.33 / 6.02 / 5.44 | 23.26 / 16.94 / 26.36 / 13.57 | 63 / 63 |
| B | 175200 | 6.05 / 10.95 / 5.63 / 6.00 | 23.89 / 16.83 / 21.60 / 16.14 | 55 / 58 |
| C | 181200 | 7.23 / 8.96 / 4.29 / 5.08 | 27.34 / 14.51 / 24.76 / 11.46 | 55 / 60 |

[HTTP results](abc/http.csv) include route rates, first byte, first
complete event, time until the terminal event and total p50/p95/p99.
The [window join](abc/alignment.csv) uses the driver start and end times
against the three-node sampler. B's last scheduled drain window ran past
the empty barrier and had no in-window node sample. It remains in the
HTTP totals. Periodic diagnostics cannot attribute an individual latency
to a specific snapshot. GC collection deltas are available only for HTTP
windows and short controls. The isolated sampler provides managed heap
and allocation counters, without per-generation collection or pause times.

In each mode, [separate probes](abc/probes.csv) recorded 16 complete
slow-reader or three-second streams, eight client cancellations after the
first event, and two deliberate restart interruptions after the first
event of a 30-second stream. All three [worker gauges](abc/slots.csv)
returned to zero for both queue depth and chat cache blocks after every
probe group. Slow readers paused for 150 ms between reads. These small
demo frames exercise incremental reception and cancellation without
establishing a sustained socket backpressure limit.

## Historical SSE comparison

The [earlier 113 to 174 ms observation](queue-depth.md) came from other
revisions. To investigate it, the same driver ran 22 fresh clusters
with 400 warm-up and 12,000 measured requests each at 32 clients, 50 ms
stream delay, balanced gateways and the historical Metrics policy.
The additional asynchronous route used its own receiver journal.
All 264,000 measured requests passed, including 66,000 async receipts.
For the old runtime the launch settings, hash and supervisor process
group identify A. It predates the mode and process-ID gauges.

| Binary and mode | Runs | Median requests/s | Median first byte p99 ms | Range ms |
|---|---:|---:|---:|---:|
| d81cfedf A | 4 | 863 | 190.6 | 39.3–214.4 |
| Current A | 8 | 841 | 151.8 | 53.6–220.9 |
| Current B | 6 | 832 | 213.6 | 80.7–221.3 |
| Current C | 4 | 794 | 197.2 | 88.7–202.5 |

The matched before/after subset alone gave median first-byte p99 of
190.6 vs 158.7 ms. It includes all code changes between the two heads.
A/A runs 02 and 03 measured 100.5 and 216.9 ms. C/C runs 07 and 08
measured 88.7 and 202.5 ms. The same configuration can move more than
the historical difference. **The SSE performance comparison is
inconclusive.** No causal regression or improvement can be assigned to
offload removal, overlap or cloning from this series.

[Controls](abc/controls.csv) and [percentage changes](abc/control-deltas.csv)
retain both orders and same-mode comparisons. The existing numerical
screens are throughput −10%, tail +10%, CPU/request +20%, RSS +10%
and Raft entries/request ×2. Six of 14 same-mode comparisons and 11 of
28 cross-mode comparisons exceeded at least one threshold. Several pairs
share an endpoint. These are descriptive screens on admission records.
The standard HTTP comparator requires a different results schema.

## Fixed Files path, failures and limits

The default inline threshold remains configurable at 1 MiB. The adaptive
offload policy was removed. Batching, routing, admission, retries, DLQ,
callbacks, existing Files references and cleanup retain their established
paths. [Boundary tests](abc/boundaries.csv) sent six bodies through three
gateways per combination of 1 MiB, 1 MiB + 1 and 2 MiB with Content-Length
or chunked transfer. At exactly 1 MiB each replica had zero files. Above
it each had six before and after restart, then zero after delivery. All
36 receipts matched. The two-copy control used distinct declared roots
on the same SSD. For historical adaptive runs use the code and scripts
identified in the [original replay](depth/REPLAY.md).

The first mixed pilot sorted process journals by filesystem enumeration.
It reported 200 before the earlier 500. The retained timestamps and attempt
numbers showed the opposite order. The corrected verifier sorts by receipt
time and has a reversed-file regression test. Fresh 10,000-message mixed
pilots passed for B, C and A. The original failed evidence remains local.
Startup and shutdown logs include leader-unavailable messages. Isolated B
also logged read barrier and quorum errors, and mixed B logged a target
change before dispatch. The client and receiver audits above include every
accepted queue message. No claim is made that every internal attempt ran
without error.

[Resource monitoring](abc/space.csv) recorded a minimum of 81.058 GB free
on the Mac during mixed C and 116.206 GB in the VM. The narrowest reserve
was 1.058 GB above the required floor. Budget extra space for repeated
runs. The watchdog sampled free space, inodes, memory and swap independently.
No timed role overlapped a build or cleanup. Verified temporary publications
and a private package cache were removed between campaigns. Raw receipts,
failed attempts, manifests and volumes remain local under
`artifacts/lts-398-abc-20261231`. The 30-day policy selected zero files.

**Next decision.** Retest B in repeated reverse-order capacity trials with
separate hosts and disk-full recovery before considering a public setting.
Keep C opt-in while investigating stable offsets during drain. Repeat the
Metrics controls on isolated hardware with lower same-build variance.


## Validation

The frozen tree passed 3,156 Release tests. The offline reporting change
brought that total to 3,160. Coverage included DurableStreamTests,
StreamBroadcastTests, StreamEndpointTests, StreamScalingTests, snapshot
publication and the Files boundary suite. The eight Python suites passed
140 cases, with four Windows-only Job Object checks skipped. The benchmark
Sonar boundary check passed locally. The documentation site passed 17 tests
and its static export checked 24 pages. Native AOT publication completed
with existing MemoryPack.Core and ConfigurationManager analyzer warnings.
No package version, lockfile or production setting changed.
