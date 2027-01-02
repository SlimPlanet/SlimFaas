# One million queued messages across a full restart

31 December 2026 · [#643](https://github.com/SlimPlanet/SlimFaas/pull/643) ·
[#398](https://github.com/SlimPlanet/SlimFaas/issues/398) · [#615](https://github.com/SlimPlanet/SlimFaas/issues/615)

**Capacity demonstrated on one Mac.** Each of three Native AOT processes
reported **1,000,000 ready items** in the same queue at the same barrier.
There were zero in flight and zero pending retry. All three reached the
same counts after a full cluster restart. Releasing the consumers produced
1,000,000 matching receipts, no duplicates, missing elements or bad bodies,
and three empty replicas. Bodies were **128 bytes**. The highest completed
4 KiB test held **250,000** at once. Neither result establishes a production
limit, a sustained delivery rate or performance on independent machines.

**LTS decision.** Keep the 1 MiB inline threshold, existing WAL geometry,
admission settings and snapshot triggers. Leave both new options disabled
by default. The adaptive path reduces queue values at a high cost in Files
operations. The incremental writer can reuse stable prefixes during fill.
It still traverses the frozen state and rewrites almost the entire queue
as the head moves. Keep qualification open.

## What changed since the previous replay

The [28 December controls](../2026-12-28/) used mixed admission and SSE.
The [29 December accounting and readiness work](../2026-12-29/) separated
offered work from delivery. [30 December](../2026-12-30/lts-admission.md)
measured Files proofs, overload and platform effects. The [31 December
64 KiB replay](wal64-endurance.md) at `9bc8c0fe` used the `74abd232`
runtime and counted deliveries over time. That series did not hold
millions of live entries. The new commits on the same branch add the
depth fixture (`fb5d2ba6`), opt-in adaptive offload (`c7c1bbed`) and
opt-in snapshot writer (`9ad695fd`). The earlier results stay separate.

## Protocol

* One M4 Pro, 14 cores, 48 GiB, APFS, macOS 26.7.3, .NET SDK 11.0.101.
  The client, three gateways, Raft members and Python receiver shared this
  host. Separate paths do not provide independent failure domains.
* Use fresh persistent volumes. Keep the 500-entry or 32 MiB triggers,
  durable flush and cleanup. Gate the Local worker before reservation.
  Rotate 32 concurrent senders across three public HTTP gateways. Write
  deterministic bodies and an acceptance journal progressively. Reject
  any status other than 202, duplicate ID or incomplete journal.
* At full depth, stop the entire cluster and restart from the same
  volumes with the gate still closed. Check all counters again before
  release. Check zero on every member and wait for body cleanup. Join
  fsynced receipt records to expected request ID, element ID, size and
  SHA-256 using SQLite on disk with an 8 MiB page cache. This detects
  observed duplicates and corruption without promising exactly-once delivery.
* [Timings and hashes](depth/rates.csv) include client HTTP p50/p95/p99.
  Restart ends at three ready responses. Drain includes zero confirmation
  and cleanup, then receipt reconciliation runs separately. Arrival columns
  measure time since the restored barrier in 10 ms bins. These include the
  intentional queue wait after release. They are distinct from HTTP latency.
* [Node windows](depth/nodes.csv) cover empty to full and restored to
  drained. Counters are deltas within a single process lifetime. CPU and
  allocations are per message per node. RSS, managed heap and oldest age
  are sampled peaks. Boundary disk bytes use allocated file blocks, which
  can count shared extents more than once. Kernel write counters use
  Darwin process rusage or Linux procfs. They include WAL and other process
  writes. They cannot establish actual SSD media writes after caching,
  filesystem sharing and device amplification. Empty fields denote unavailable
  measurements. Snapshot capture has 100 ns counter resolution and can
  round to zero. Publication includes the POSIX directory sync.
* The independent [guard](depth/space.csv) tracks available bytes, inodes,
  memory and swap on the host and VM. The depth budget covers three
  replicas, three snapshot generations, WAL, Files and journals. At 4 KiB,
  the initial 86.52 GB free ruled out 250k, 500k and 1M before startup.
  After cache reclamation, 91.52 GB cleared the 91.12 GB budget for a new
  250k run. The guard would require 101.40 GB for 500k and 121.94 GB for
  1M, beyond the free space available. No 1M × 2 MiB run was attempted.

## Cost at the million barrier

The queue held 128 MB of bodies and 355.89 MB of tracked state per member,
about 228 additional bytes per item. The latest full snapshot was 431.41 MB.
Each data directory occupied 445.01 MB of allocated blocks at the barrier.
Peak RSS was 1.23–1.24 GB per member during fill and 1.88–2.51 GB during
drain. Managed peaks were 1.00–1.02 GB and 1.52–1.79 GB respectively.
Snapshot reads took 4.50–4.58 s within 6.86 s to three ready responses.

| Per member | Fill | Drain |
| --- | ---: | ---: |
| Published snapshots | 65 | 252 |
| Logical GB published | 14.25 | 54.66 |
| GB reused after byte comparison | 11.35 | 0 |
| Kernel write GB | 4.39–4.42 | 58.26–58.66 |
| Serialization s, cumulative | 15.46–16.66 | 137.98–177.44 |
| Durable flush s, cumulative | 2.53–3.82 | 53.18–76.34 |
| Publication s, cumulative | 0.92–1.18 | 5.64–8.43 |

The [snapshot writer](../../how-it-works.md) captures an immutable root at
the applied index and term. One background writer may overlap subsequent
commands. The next trigger waits if necessary. Where supported it clones
the last complete file privately, compares exact bytes at matching offsets
and skips identical blocks. Other filesystems can stream a complete
snapshot. Publication retains the full existing format with no delta chain.
The Raft snapshot pointer advances only after flush and atomic publication.
A moving FIFO head changes offsets. A future stable segment index would
need its own compatibility, crash and replacement tests.

The [adaptive policy](../../async-functions.md) reads the indexed byte
counter per function with hysteresis. It leaves small messages and existing
entries alone. It uses the existing Files proof and cleanup lifecycle,
including retries, callbacks and DLQ. Keep immutable multi-body segments
as a separate design. A shared segment needs a durable extent map, per-body
ownership through retries and DLQ, an atomic replicated seal before 202
and safe reclamation when the final reference disappears. Deleting a
shared file on the first successful delivery would lose other messages.

## Depth ladder and fresh WAL controls

Native AOT on macOS, one observation per cell. All rows reconciled.
The 128-byte reference at 10k / 50k / 100k (`r`) used the frozen runtime
with the reservation gate. The incremental runs (`s`) used `9ad695fd`.
At 100k, fill changed from 35.51 to 34.96 s and drain from 131.28 to
131.39 s. No reference measurement exists at 1M. The smaller controls
do not establish a speedup there.

| Body | Simultaneous | Fill s | Restart s | Drain s | HTTP p99 ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| 128 B | 10,000 | 3.56 | 3.34 | 16.10 | 15.40 |
| 128 B | 50,000 | 17.01 | 2.47 | 62.47 | 16.48 |
| 128 B | 100,000 | 34.96 | 3.79 | 131.39 | 16.29 |
| 128 B | 250,000 | 88.78 | 3.54 | 326.94 | 19.78 |
| 128 B | 500,000 | 179.20 | 4.57 | 677.06 | 19.54 |
| 128 B | 1,000,000 | 374.94 | 6.86 | 1,482.55 | 22.36 |
| 4 KiB | 10,000 | 5.25 | 3.57 | 16.07 | 28.47 |
| 4 KiB | 50,000 | 26.59 | 2.91 | 72.61 | 32.43 |
| 4 KiB | 100,000 | 53.62 | 4.17 | 141.40 | 43.01 |
| 4 KiB | 250,000 | 175.64 | 5.65 | 491.53 | 193.03 |
| 1 MiB | 64 | 2.70 | 3.57 | 1.58 | 1,704.85 |
| 2 MiB | 48 | 0.23 | 3.33 | 1.55 | 142.98 |
| 380 × 4 KiB + 20 × 2 MiB | 400 | 0.34 | 3.33 | 6.13 | 47.33 |

At 1M, 2,667 HTTP 202/s during fill translated to 675 deliveries/s
during drain. The restored-barrier to receipt p50/p95/p99 was
783/1,412/1,464 seconds. This is a material queueing delay.
The large-payload rows are short integrity checks. Exactly 1 MiB stayed
inline while 2 MiB went through Files. Reconciliation required zero
remaining body files after drain.

The fresh 250k × 4 KiB retry used the post-job-fix `535ef0dc` runtime
tree. It accepted 1,423/s and drained 509/s. Each replica retained
1.103 GB allocated at full depth. Peak RSS reached 1.81 GB during fill
and 3.02 GB during drain. Of 18.26 GB published on fill, each reused
3.97 GB. During drain each published 35.08 GB with zero bytes reused.
Headroom fell to 84.64 GB at minimum. Higher depth increased HTTP p99
from 43 to 193 ms while p50 stayed near 16 ms.

All WAL pairs below used 50,000 messages, incremental snapshots, three new
volumes and the same concurrency. Native chunks were 16 KiB on macOS and
4 KiB on Linux. Only the explicit 64 KiB runs created override markers.

| Platform, body | Fill s native → 64 KiB | Drain s native → 64 KiB | HTTP p99 ms native → 64 KiB |
| --- | ---: | ---: | ---: |
| Mac, 128 B | 17.01 → 16.71 | 62.47 → 66.44 | 16.48 → 15.04 |
| Mac, 4 KiB | 26.59 → 20.14 | 72.61 → 67.26 | 32.43 → 22.37 |
| Linux, 4 KiB | 52.29 → 20.75 | 70.90 → 67.52 | 62.03 → 27.19 |

The Linux fixture also passed 10k × 128 B. It used the trimmed managed
linux-musl-arm64 runtime in a network-isolated Podman container with 6 CPUs
and 8 GiB. The VM had 7 CPUs and 15 GiB. Linux shared the Mac SSD. Initial
Linux and early reference roles lack per-node kernel write counters.
The PID parser now follows direct Linux launches and the inner macOS
runtime. A fresh 10k × 4 KiB Linux WAL64 run verified the counters.
Keep existing volume markers. Single trials and variation between platforms
are insufficient to change the default.

## Four-way 64 KiB comparison

All four runs used the same binary and a distinct storage root per Raft
member with durable writes and two required copies. A 2 MiB high watermark
and 1 MiB low watermark enabled adaptive Files admission for new bodies at
least 64 KiB long. No pressure-based refusals were used. All 640 messages
passed each time. Disk and writes sum the three members at or through fill.
State is the tracked value on member 0, excluding the external bodies.

| Enabled | Fill s | HTTP p99 ms | Drain s | State MB | Data MB | Body files | Writes MB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Neither | 1.69 | 170 | 6.94 | 42.09 | 126.62 | 0 | 358.39 |
| Adaptive | 18.74 | 1,533 | 5.40 | 4.79 | 123.04 | 1,549 | 192.66 |
| Snapshots | 1.66 | 153 | 6.93 | 42.09 | 126.58 | 0 | 360.28 |
| Both | 17.42 | 1,550 | 6.19 | 5.05 | 124.85 | 1,562 | 211.01 |

Adaptive alone cut tracked state by 88.6% but multiplied fill time by 11.
Retained disk changed little. Copies and individual file operations remain
expensive. The initial shared-identity pilot (`ftest`, `fdiag`) could
not supply distinct durability proofs. The interrupted sender recorded
non-202 responses. Both attempts remain excluded. The dedicated three-root
fixture fixed the experiment without weakening the two-copy requirement.
The 256-message rows are exploratory controls.

## Faults and job replay

[Recovery ledger](depth/recovery.csv) includes one- and five-second process
suspensions of follower, leader and quorum, full restart, offline restore and
a blank follower with both WAL layouts. The two Mac campaigns confirmed
139 and 164 mutations and recorded 10 and 14 unknown responses respectively.
No confirmed data was missing. A timeout during quorum loss does not prove a
write was rejected. Unknown outcomes stay separate. These are dedicated
fault fixtures, separate from the 1M graceful restart.

Inside Podman, only a new marked 128 MiB tmpfs reached zero bytes. Two
scenarios covered live traffic and a job journal under Raft suspension.
The first pair recovered in 6.78 and 7.49 s. The explicitly gated job kept
its terminal checkpoint. The ledger also found a separate accepted job
executed twice across orderly supervisor restart. Its original process
finished close to shutdown, before the next monitor poll could persist
the outcome. The prior harness considered the run recovered. We retain
the repetition as a defect.

[`6cb46274`](https://github.com/SlimPlanet/SlimFaas/commit/6cb46274)
gives active Local jobs one final poll interval in parallel on shutdown,
records natural exits and retries an outstanding journal transition.
It leaves forcibly interrupted jobs recoverable. Three fresh pairs
(`fault2`–`fault4`) reached zero twice each and recovered in 4.39–7.64 s
with no repeated job, missing confirmation or repeated successful HTTP
delivery. Each recorded one or two unknown responses. This preserves
at-least-once semantics. A tmpfs fault does not test device power loss.

## Historical non-regression controls

[Role metrics](depth/roles.csv) · [Comparator decisions](depth/checks.csv) ·
[Scaling](depth/scale.csv) · [SSE](depth/streams.csv) ·
[Per-member samples](depth/resources.csv)

The reference is `74abd232`. The candidate is `535ef0dc` with incremental
snapshots enabled and adaptive offload disabled. The job fix and Linux
counter change landed after the million run. Neither changes the queue
format. The historical matrix used a frozen common driver on macOS with
fresh native WAL. Each order ran twice after contradictory brackets.
In `ab` the before role is the reference, in `ba` it is the candidate.
The published role rows retain direction. Values below are medians over
eight observations per build, reference → candidate. The burst and paced
controls use 4 KiB even in the large-payload block.

| Workload | Accepted/s | Delivered/s incl. drain | HTTP p99 ms | Arrival p99 ms |
| --- | ---: | ---: | ---: | ---: |
| 4 KiB × 16 | 1,197 → 1,198 | 1,071 → 1,085 | 22.43 → 22.57 | 49 → 51 |
| 4 KiB × 64 | 2,466 → 2,479 | 2,209 → 2,228 | 48.78 → 49.68 | 177 → 185 |
| 4 KiB × 128 | 2,989 → 2,942 | 2,052 → 2,032 | 89.69 → 93.15 | 6,220 → 6,310 |
| 1,000 burst × 64, 4 KiB block | 2,403 → 2,383 | 646 → 647 | 43.27 → 44.63 | 119 → 111 |
| 2 MiB × 1 | 42.74 → 42.52 | 34.81 → 34.65 | 30.44 → 32.51 | 42 → 46 |
| 2 MiB × 16 | 141.49 → 143.29 | 113.33 → 113.91 | 178.63 → 186.65 | 499 → 487 |

**FAIL** for all four campaigns. 30/32 cross-version pairs and 15/16
same-runtime pairs failed the official limits. There were 1,324,087
asynchronous receipts across the latency, paced and burst cells and zero
recorded failures, missing or duplicate deliveries. ID-based historical
counters do not cover body digests. High concurrency built up a substantial
backlog. With only 60 paced requests and noisy controls the data cannot
isolate the cause of the tail changes.

Each SSE Metrics role used 12,000 mixed requests, including 3,000 SSE and
3,000 async. All eight roles passed integrity, with 24,000 async completions
and no 429s. Median mixed rate fell from 906 to 850/s. Median SSE first-byte
p99 went from 113 to 174 ms and SSE completion p99 from 165 to 225 ms.
Candidate first-byte p99 ranged from 68 to 392 ms. Retain this regression
signal until longer repeated stream controls establish its source.

## Endurance with 64 KiB WAL

[Slot and resource results](depth/steady.csv) · [Host and VM watchdogs](depth/monitors.csv) ·
[Prior 64 KiB results](endurance/rates.csv)

At a requested 1,900/s, the four completed long runs reconciled **9,120,000**
unique deliveries in separate runs. Each ten-minute run accounted for
1,140,000. Each thirty-minute run accounted for 3,420,000. Zero failures,
missing IDs and duplicates in those runs. The two short controls added
112,000 messages. The sweep counts IDs without body digests. Both platforms
used the `535ef0dc` runtime tree with incremental snapshots enabled, no
adaptive offload and three fresh 65,536-byte chunk markers. The independent
watcher and driver ran on the same physical host as the servers.

| Platform | Minutes | Delivered/s incl. drain | HTTP p99 ms | Arrival p99 ms, previous → new | Start lag p99 ms | Peak RSS MiB, 3 nodes | CPU ms/op |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Mac | 10 | 1,896.70 | 48 | 610 → 3,418 | 2,457 | 1,302 | 1.44 |
| Mac | 30 | 1,897.97 | 300 | 706 → 1,392 | 453 | 1,180 | 1.43 |
| Podman | 10 | 1,895.19 | 514 | 1,374 → 1,156 | 714 | 731 | 0.87 |
| Podman | 30 | 1,897.47 | 559 | 1,218 → 1,204 | 761 | 741 | 0.79 |

Delivery rates remained close to the previous replay. The 30-minute Mac
peak rose from 826 to 1,180 MiB. The ten-minute Mac run peaked at 17,034
outstanding sends. The sweep permits catch-up bursts with up to 256
senders. Arrival p99 starts at actual send time. Schedule lag precedes
the send. Keep both distributions separate and avoid attributing their
tails to one subsystem. The first Linux ten-minute attempt was interrupted
and is excluded from all rates.

## Space, validation and reproducibility

Before each measurement, both the Mac and VM had more than 80 decimal GB
available. During the first Linux ten-minute attempt, the host fell from
83.76 GB to 80.68 GB and the watcher stopped the driver (exit −15).
The VM still had over 116 GB. **After shutdown the host fell below the
requested reserve**, with a 79.3 GB reading outside the timed interval.
The drop continued without a running benchmark. The cause was not isolated.
We retained the failed ledger. Verified offline compression and removal
of generated build outputs helped restore space. Both Linux retries then
required 25 checks five seconds apart above 84.3 GB, with a stop margin
at 82.85 GB. Their host minima were 85.80 and 85.58 GB. Later authorized
download-cache reclamation made the 250k × 4 KiB test possible. No
persistent benchmark volume was removed.

**kind remains unqualified for this build.** The 14:30 UTC preflight
reported 91.31 GB available on the host and 116.02 GB on the VM. Even
the four smallest retained kind containerd directories on this host
totalled 6.74 GB. Budgeting that amount, the 5 GiB platform margin and
the host floor already required 92.11 GB before new evidence or exports.
This estimate uses local storage history, not a universal kind requirement.
No stopped cluster was repurposed. See the [dedicated cluster recipe](../2026-12-30/admission/REPLAY.md#endurance-and-kind).

Use the [commands and export scripts](depth/REPLAY.md) to reproduce the
roles. The CSVs keep successful measurements and failed preflights separate.
The depth driver includes per-node kernel write counters where available.
The historical comparators and endurance sweep lack per-scenario physical
disk attribution, complete body digests and independent restart timing.
The SSE controls report mixed CPU and RSS with route-specific latencies.
The frozen comparators do not expose every counter collected by the new
depth profile. No missing counter is treated as a measured zero.

Native AOT publication completed on macOS with IL2104 warnings in
MemoryPack.Core and System.Configuration.ConfigurationManager and IL3053
in MemoryPack.Core. Linux used trimmed managed assemblies. The current
scope does not qualify Linux AOT, independent hosts, physical disk
failure or power loss.

## Extended disk fault replay

The [Ubuntu run at 535ef0dc](https://github.com/SlimPlanet/SlimFaas/actions/runs/52950541331)
timed out waiting for all three nodes 300 s after releasing the isolated
ext4 filler. Two nodes had a leader at the final sample. The other had
applied index 798 and no leader. The supervisor log contained access
violations in the DotNext mapped WAL append path and repeated launches
while the disk was full. This occurred with the regular writer. An initial
15 s Linux tmpfs replay recovered but logged five access violations in
the first supervisor generation.

At `8bd1d35e` the Local supervisor defers restart after a node exits if
its existing WAL volume reports zero free bytes. This check is outside the
normal append path. It leaves the Raft protocol, fsync, snapshot triggers
and readiness criteria unchanged. Subsequent 15 s replays each logged two
access violations in the first generation. A running process can still die
on a mapped write to a full filesystem. The restart guard cannot prevent
the original fault or guarantee recovery in every timing window.

| 15 s role | Confirmed | Unknown | Missing confirmed | Repeated successful delivery | Disk / job recovery s |
| --- | ---: | ---: | ---: | --- | ---: |
| CI control before restart guard | 165 | 61 | 0 | 0 | 3.57 / 6.44 |
| CI settings, replay 1 | 169 | 131 | 0 | 1 stream | 3.87 / 7.47 |
| CI settings, replay 2 | 159 | 129 | 0 | 1 async | 5.03 / 6.51 |
| Production triggers, incremental | 22 | 49 | 0 | 0 | 3.75 / 7.37 |

The CI profiles used the accelerated chaos fixture and an API smoke stage.
The production profile used only the fault stages. Counts are per run,
not per phase. Recovery success in this harness allows redelivery.
The async repeat retained the same element ID. The stream repeat used
two delivery IDs for one published message. Both had two successful
receipts. Suppressing a retry without a durable acknowledgement would
risk losing work. Consumers still need idempotent side effects. Keep
unknown responses and duplicates visible when comparing the runs.

A final Mac Native AOT 10,000 × 128 B smoke run passed full restart and
body reconciliation after the restart change. The full .NET suite passed
3,145 tests with zero skips, alongside 51 focused Python tests and the
benchmark boundary check. The million run predates this supervisor-only
change. See [recovery details](depth/recovery.csv) and [SSE node
observations](depth/stream-nodes.csv).

## Next work

1. Investigate mapped WAL allocation and terminal restart behavior on
   isolated ext4. Exercise repeated failures during commit and snapshot
   publication and retain duplicate and unknown-outcome ledgers.
2. Profile drain write amplification with stable queue segments, protecting
   the durable snapshot boundary and restoration from a blank follower.
3. Isolate the generator and target, repeat the SSE and 1,900/s controls,
   then run dedicated kind and larger 4 KiB depths on provisioned storage.
   Keep the same-runtime gates and admission accounting in the decision.
