# Local queue snapshots at one million messages · 1 January 2027

**LTS recommendation for [#398](https://github.com/SlimPlanet/SlimFaas/issues/398)**
Keep A as the default. B is the first candidate for further qualification.
It shortened the observed end-to-end cycle by about 5.9% in both profiles
without adding block encoding, clone support or a prediction policy.
This evidence covers one Mac. This campaign does not clear the LTS performance gate.

**D reduced CPU but missed the enqueue tail budget.** C minimized write
traffic during fill. E gave up some of those savings and recovered most of
C's drain penalty. Against B, E saved 8.2% and 9.9% of cycle process writes
but changed mean elapsed time by less than half a percent. That trade-off
does not yet justify maintaining the policy in the production path.

**Integrity passed in 20 completed trials.** Two additional E attempts hit
the disk guard and remain incomplete. The [offline report command](de/REPLAY.md)
therefore returns INCONCLUSIVE for the whole campaign. HTTP streaming
integrity passed. The independent Metrics performance comparison is also
inconclusive because the same-build controls varied too much.

## Design and evidence

All five paths used [3eb75147](https://github.com/SlimPlanet/SlimFaas/commit/3eb751470cad54cc165b6b8fa58353d510c5b906)
on a 14-core Apple M4 Pro, 48 GiB, APFS, macOS 26.7.3, .NET 11.0.101,
Native AOT osx-arm64 and a Release managed driver. See the [replay and
hashes](de/REPLAY.md). The [earlier A/B/C results](../2026-12-31/snapshot-modes.md)
are context only. No defaults, Files threshold, wire format, Raft decisions,
WAL settings, routing, admission or retention changed.

| Mode | Writer used for a local publication |
|---|---|
| A | Standard full serialization. The following command joins the writer. |
| B | Same full serialization with overlapping apply. |
| C | Overlap, 64 KiB queue blocks, clone and exact same-offset comparison where available. A missing clone uses sequential blocks. |
| D | Overlap and C's block encoder with a null source. Ineligible items use ordinary serialization. |
| E | Overlap and a single local B or C decision per snapshot. No durable strategy state. |

The [mirrored 10k and 100k pilots](../2026-12-31/de/decision.md) selected
B before E was implemented. The E pilots then fixed the thresholds before
the main comparison. Each profile ran A B D C E followed by E C D B A
on fresh volumes, serially, with maintenance gaps. This nests each requested
pair inside its two references. The first five are the primary runs.
The second five are independent confirmations in reverse order.
Each mean uses two runs. They are descriptive and have no confidence bound.

Three Local Raft members shared one physical host. The driver verified
gateway ports 30121–30123, runtime PIDs distinct from the Mac launchers,
effective modes, native 16,384-byte WAL chunks and the 500-entry or
32 MiB snapshot triggers. Each trial used 32 producers, 128-byte bodies
and one async queue. Consumers of this queue waited before reservation.
All three members reported 1,000,000 ready together, zero in flight and
zero waiting to retry. After stopping all nodes and reopening their own
volumes, the same checks preceded release. Every HTTP 202 was joined to
an independent receipt by producer ID, queue element ID, byte length and
SHA-256. Each completed run had one million unique receptions, zero missing,
invalid or duplicate receipts, zero remaining queue items and no remaining
Files payloads. The two interrupted attempts are excluded from these totals.

## Timings

Fill is the producer interval. Ready measures restart to three ready endpoints.
Drain runs from consumer release through the observed empty and cleanup
barrier. Cycle runs from the empty baseline to that barrier. It includes
acceptance indexing, checkpoint checks, shutdown, readiness and any held
callback or retry wait. Final offline reconciliation is outside the cycle.
[Capacity](de/capacity.csv) includes accepted and delivered rates, HTTP
p50/p95/p99 and receipt arrival quantiles from release in 10 ms bins.
A receipt arrival offset measures backlog service progress. It does not
estimate one request's round trip.

| Profile and order | Fill s | Ready s | Drain s | Cycle s | HTTP 202 p99 ms |
|---|---:|---:|---:|---:|---:|
| isolated-01-A | 415.01 | 7.06 | 1496.23 | 1927.33 | 21.25 |
| isolated-02-B | 373.56 | 6.90 | 1408.23 | 1797.20 | 21.17 |
| isolated-03-D | 379.47 | 6.88 | 1412.85 | 1807.93 | 21.93 |
| isolated-04-C | 372.60 | 6.87 | 1512.76 | 1901.10 | 21.61 |
| isolated-05r-E | 368.05 | 7.74 | 1412.16 | 1796.41 | 21.32 |
| isolated-06-E | 364.68 | 6.89 | 1417.25 | 1797.31 | 20.66 |
| isolated-07-C | 366.71 | 6.88 | 1457.93 | 1840.28 | 21.49 |
| isolated-08-D | 394.81 | 7.92 | 1386.90 | 1797.65 | 24.71 |
| isolated-09-B | 380.12 | 6.88 | 1417.20 | 1813.18 | 21.14 |
| isolated-10-A | 398.21 | 6.87 | 1495.43 | 1909.27 | 21.04 |
| mixed-01-A | 385.33 | 7.94 | 1475.93 | 1938.74 | 20.25 |
| mixed-02-B | 364.07 | 6.78 | 1368.59 | 1809.25 | 20.51 |
| mixed-03-D | 366.57 | 7.93 | 1402.87 | 1863.38 | 21.33 |
| mixed-04-C | 357.30 | 7.74 | 1466.39 | 1901.79 | 20.20 |
| mixed-05r-E | 363.69 | 7.92 | 1423.07 | 1863.52 | 20.42 |
| mixed-06-E | 365.22 | 7.95 | 1387.79 | 1833.17 | 20.88 |
| mixed-07-C | 360.42 | 6.88 | 1458.39 | 1898.82 | 20.94 |
| mixed-08-D | 380.75 | 7.94 | 1408.18 | 1868.70 | 23.34 |
| mixed-09-B | 366.53 | 6.69 | 1419.32 | 1880.02 | 20.43 |
| mixed-10-A | 396.43 | 6.89 | 1504.16 | 1981.27 | 20.63 |

## Cost and comparisons

Process writes are kernel counters summed across the three node PIDs.
They include WAL and background work. They cannot measure physical SSD
writes, flash amplification or SSD endurance. CPU sums the same three
processes per accepted or delivered message, including Raft, monitoring
and any shared traffic. RSS is the sampled peak of the concurrent sum.
The following rows average two runs. Paired values show fill / drain.

| Profile | Mode | Process writes GB | CPU ms/message | Peak RSS GB | Cycle process writes GB | Cycle CPU s |
|---|---|---:|---:|---:|---:|---:|
| isolated | A | 47.274 / 174.330 | 0.638 / 1.581 | 3.760 / 5.984 | 221.60 | 2248.6 |
| isolated | B | 47.184 / 174.637 | 0.637 / 1.570 | 3.687 / 6.062 | 221.82 | 2236.4 |
| isolated | C | 10.125 / 175.664 | 0.594 / 1.502 | 3.657 / 6.089 | 185.79 | 2124.9 |
| isolated | D | 47.165 / 174.748 | 0.606 / 1.440 | 3.688 / 5.940 | 221.91 | 2075.6 |
| isolated | E | 29.080 / 174.555 | 0.613 / 1.575 | 3.679 / 5.829 | 203.64 | 2217.6 |
| mixed | A | 47.157 / 174.902 | 0.682 / 1.708 | 3.744 / 6.065 | 223.39 | 2431.3 |
| mixed | B | 47.492 / 175.185 | 0.670 / 1.680 | 3.753 / 6.052 | 224.01 | 2392.8 |
| mixed | C | 14.219 / 175.730 | 0.632 / 1.633 | 3.725 / 6.106 | 191.27 | 2309.2 |
| mixed | D | 47.440 / 175.335 | 0.647 / 1.591 | 3.701 / 6.014 | 224.78 | 2282.3 |
| mixed | E | 24.985 / 175.467 | 0.647 / 1.699 | 3.773 / 6.072 | 201.76 | 2387.0 |

Change in percent, candidate relative to reference, computed from the
unrounded means. Negative values mean less elapsed time or resource use.
The [full comparison CSV](de/percent.csv) includes the four individual
comparisons for each pair and the ratio of means. [Totals](de/totals.csv)
also show the sum of the three active intervals separately from elapsed
cycle time. Process costs across the cycle use sampled per-generation
deltas through the last pre-stop and drained observations. They exclude
unobserved shutdown work.

| Profile | Pair | Fill | Ready | Drain | Cycle | Cycle CPU | Cycle writes | Fill writes | Enqueue p99 |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| isolated | B vs A | -7.32 | -1.09 | -5.56 | -5.90 | -0.54 | 0.10 | -0.19 | 0.03 |
| isolated | D vs B | 2.73 | 7.37 | -0.91 | -0.13 | -7.19 | 0.04 | -0.04 | 10.25 |
| isolated | C vs D | -4.52 | -7.02 | 6.11 | 3.77 | 2.37 | -16.28 | -78.53 | -7.58 |
| isolated | E vs B | -2.78 | 6.15 | 0.14 | -0.46 | -0.84 | -8.20 | -38.37 | -0.78 |
| isolated | E vs C | -0.89 | 6.32 | -4.76 | -3.95 | 4.36 | 9.61 | 187.21 | -2.62 |
| isolated | E vs D | -5.37 | -1.14 | 1.06 | -0.33 | 6.84 | -8.24 | -38.34 | -10.01 |
| mixed | B vs A | -6.54 | -9.15 | -6.45 | -5.89 | -1.58 | 0.28 | 0.71 | 0.15 |
| mixed | D vs B | 2.29 | 17.76 | 0.83 | 1.16 | -4.62 | 0.34 | -0.11 | 9.10 |
| mixed | C vs D | -3.96 | -7.82 | 4.05 | 1.84 | 1.18 | -14.91 | -70.03 | -7.88 |
| mixed | E vs B | -0.23 | 17.84 | 0.82 | 0.20 | -0.24 | -9.93 | -47.39 | 0.89 |
| mixed | E vs C | 1.56 | 8.56 | -3.90 | -2.73 | 3.37 | 5.48 | 75.72 | 0.38 |
| mixed | E vs D | -2.46 | 0.07 | -0.01 | -0.95 | 4.58 | -10.24 | -47.33 | -7.53 |

* **B versus A.** The cycle shortened in both orders in both profiles.
  Write volume changed by less than 1%. No comparison crossed the screens.
* **D versus B.** Encoding alone reduced fill CPU by 4.9% isolated and
  3.5% mixed. Drain CPU fell by 8.3% and 5.3%. The cycle barely changed
  and memory did not consistently improve. On the reverse runs, D's
  24.71 and 23.34 ms p99 exceeded both enclosing B references by over
  10%. The [last 200k acceptances](de/tails.csv) reached 36.48 and
  44.47 ms, against 23.10 and 22.16 for reverse B. The forward runs
  stayed within the whole-run budget. These completion bins locate a
  slowdown without assigning its cause to a particular write. Retain the
  failed observations and leave D experimental.
* **C versus D.** Cloning and comparison cut fill process writes by
  78.5% and 70.0%. The moving FIFO head left zero same-offset matches
  across every drain. C took 6.1% and 4.0% longer to drain.
* **E versus B, C and D.** E saved 38.4% and 47.4% of B's fill writes
  while taking 0.14% and 0.82% longer to drain. It drained 4.8% and
  3.9% faster than C. Its cycle CPU exceeded D by 6.8% and 4.6%.
  In mixed traffic E took 54.48 s longer to drain than B in the first
  order and 31.54 s less in the reverse order. A consistent speedup
  over B is unsupported.

We screened each candidate against both enclosing references for throughput
−10%, HTTP p99 +10%, CPU/message +20%, RSS +10% and Raft entries/message
×2. All four exceedances in 48 comparisons were the two D observations
against both B references. Neither reference changed a given candidate's
verdict. No conflicting reference vote required another depth block.
These screens use the available depth measures. They do not convert the
depth schema into a standard HTTP comparator pass.

[Per-node windows](de/nodes.csv) give allocations, heap, peak RSS, disk,
capture, serialization, waits, durable flush, publication, restore and clone
counters. [Boundary deltas](de/phases.csv) separate generations and the
mixed checkpoint and release barriers. The isolated sampler provides no
per-generation GC counts or pause distribution. Collection counts are
available in the HTTP windows and controls. Sampled counters can lag the
last publication. Actual writer decisions below come from publication logs.

## Did E choose well?

E uses aggregate indexed queue payload as a cheap eligibility check.
Below 64 KiB, without a source or on an unsupported platform it uses B.
With an eligible source it probes C immediately. Only successful publication
advances policy history. Compared and reused bytes come from the same
writer. Fewer than 65,536 bytes compared, including zero, give no ratio.
Two consecutive significant samples below 10% select B. In B, every eighth
eligible publication tries C. A probe above 30% returns to C. A middle
ratio preserves the current strategy. A clone failure uses B and backs off
further attempts. Serialization, sync and publication failures still fail.
Installation and restart clear the history. No scenario or phase enters
this decision.

We checked 19,047 publication records against node and PID lifetimes.
D wrote 12,755,304 blocks with no clone attempts, comparisons or reuse.
[Writer counts](de/writers.csv) cover the full process generations, including
the forced Stream checkpoint. [Decision records](de/decisions.csv) keep
seeds, first probes, low samples and switches. The local raw logs retain
every probe. [Validation](de/validate.py) independently replays the policy.

| E role | Fill switches to B / back to C | Drain switches to B / back to C | Failed comparisons avoided vs corresponding C | Compared GB avoided |
|---|---:|---:|---:|---:|
| Isolated forward | 9 / 9 | 3 / 0 | 2,190,123 | 142.56 |
| Isolated reverse | 9 / 9 | 3 / 0 | 2,182,218 | 142.05 |
| Mixed forward | 6 / 6 | 3 / 0 | 2,183,871 | 142.16 |
| Mixed reverse | 9 / 6 | 3 / 0 | 2,186,148 | 142.31 |

The 75 strategy changes across four E trials and three nodes comprise
45 fallbacks and 30 resumptions. Seeds, probes and restart resets do not
count as transitions. On fill the policy sometimes missed a run of useful
matches. Mixed E wrote 16.1 GB in one fill and 33.9 GB in the other.
In each drain, every node selected B after the second publication, 9.43–9.92 s
after the pre-release boundary. Each then made 31 periodic probes and
never resumed C. E compared 1,362,942 blocks versus 10,105,302 for C,
with no matches for either. That is **8,742,360 fewer unsuccessful
comparisons (86.5%)** and 569.07 GB less compared. This is a difference
between paired runs. The counterfactual for any single skipped block
is unobserved.

Without restart, the two-queue serializer and real WAL fixtures switched
to B after publication 10, returned to C at 18 on refill and fell back at
20 under concurrent turnover. Both queues held 48 entries at each subsequent
boundary. Probes 28 and 36 left B selected. The deterministic exercise
covers delay and hysteresis. It does not exclude mispredictions on real
traffic, particularly during fill.

## Durable Streams, HTTP and SSE

**Stream integrity passed.** The million belongs to the async queue.
Each of the ten completed mixed runs appended four Stream events across
idle, fill, full and drain. The same three gateways and SlimData nodes
served the queue and these independent subscribers. At the plateau the
first acknowledged, the second waited after HTTP 202 and the third was
scheduled to retry after an intentional 500. Writes to a test key advanced
the ordinary snapshot threshold. The harness located the exact body and
both pending state markers in a newer index-term file on every member.
It checked lag 0/1/1 after publication and after restart before resolution.

Across **40 events and 120 event/subscriber pairs**, [subscriber journals](de/streams.csv)
recorded 130 completed attempts, including ten deliberate 500s and ten
successful retries. Both ACKs returned 204. No successful delivery repeated.
There were no observed losses, unknown outcomes or lease expirations in
the completed trials. Every final lag was zero. All three gateways verified
ordered history with the last three events retained. Ten oldest events
expired by retention, returning 410. This small exercise cannot establish
exactly-once execution. It excludes the incomplete mixed attempt.

**Streaming integrity passed.** The 16-client mixed workload used 600
requests per idle and full window and 3,000 per active window, about every
30 s during fill and drain. All 1,809,000 measured requests succeeded,
603,000 each on ordinary HTTP, SSE and OpenAI-compatible chat. There were
no 429s, 5xx responses or unexpected cuts in these windows. The driver
verified bytes, event order and final `done` or `[DONE]` markers.
[Route and phase results](de/http.csv) include counts, errors, first body
byte, first complete event, inter-event gap and total p50/p95/p99 where
available. The following values are the larger of the two per-run p99s
in ms, in idle / fill / full / drain order. The idle C outlier is retained.

| Mode | Requests | SSE first byte | Chat first byte |
|---|---:|---|---|
| A | 377,400 | 7.85 / 9.35 / 5.57 / 5.72 | 26.35 / 17.59 / 23.22 / 15.17 |
| B | 353,400 | 7.64 / 10.89 / 6.71 / 5.48 | 28.75 / 17.43 / 24.40 / 12.59 |
| C | 365,400 | 152.40 / 8.65 / 5.29 / 5.42 | 160.99 / 14.14 / 25.98 / 13.61 |
| D | 359,400 | 7.73 / 8.95 / 7.10 / 5.96 | 23.09 / 17.13 / 24.14 / 15.57 |
| E | 353,400 | 6.18 / 11.91 / 6.54 / 5.66 | 24.64 / 18.29 / 24.33 / 14.92 |

[Window alignment](de/alignment.csv) found sampled publication increases
in 550 of 599 fill or drain windows and an active writer in 120. Three
edge windows lacked an in-window node sample. HTTP results include those
windows. Sampling cannot assign an individual tail to a writer.
[Progressive probes](de/probes.csv) completed 80 slow-reader and 80 long
streams. Another 80 clients cancelled after the first event and 20 streams
were deliberately cut by the full restart. [Capacity checks](de/slots.csv)
found zero busy slots and chat cache blocks after all 40 probe groups.

**SSE performance is inconclusive.** Two complete mirrored Metrics blocks
used 12,000 measured requests per run, 400 warm-ups, 32 clients and
a 50 ms stream delay. All 240,000 measured responses passed the control
checks. Of ten [same-mode comparisons](de/control-deltas.csv), eight crossed
a repository threshold. So did 22 of 48 cross-mode comparisons. A's first
byte p99 alone ranged from 38.72 to 227.08 ms. The [control records](de/controls.csv)
keep CPU, RSS, GC, Raft and latency values. Control tails combine the
streaming routes. The separate historical comparison remains unresolved.

## Failures, safeguards and qualification limits

Both original E trials reached and restored the full plateau before a
host volume budget stop. The last [guard samples](de/space.csv) recorded
80.409 GB free in mixed and 80.213 GB in isolation. Their partial journals
contain 280,494 and 126,054 receipt lines. The missing outcomes are unknown.
Both failed directories, original WAL, snapshots and logs remain local.
The successful `05r` directories are fresh retries with identical inputs.
The first reverse D mixed preflight also deferred launch at 85.98 GB.
No thresholds were relaxed. The interrupted attempts coincide with rapid
changes in free space, also observed without a running workload. The cause
cannot be attributed to E from process write counters.

Completed million-message runs sampled at least 81.44 GB free on the Mac.
The Podman VM stayed above 116 GB throughout. These are decimal bytes
and sampled minima. The VM only supplied a space and memory guard.
The run order includes breaks for mirrored controls, verified lossless
archiving and cleanup. The outputs were hashed before and after compression.
Only inactive regenerable caches and build outputs were removed. The local
maintenance logs record paths, timestamps and free space. [Evidence hashes](de/evidence.csv)
allow the retained inputs and large journals to be checked.

All 3,190 Release tests passed. The focused cases include byte equality
for identical frozen states, mixed eligible and ineligible rows, retry and
reservation metadata, every directed cross-mode reader, single-writer
overlap, interruption before publication, replay, index, term and
installation on a fresh replica. All six [Files probes](de/boundaries.csv)
passed in E with known length and chunked framing. At exactly 1 MiB the
body stayed inline. At 1 MiB plus one byte and 2 MiB the references survived
restart and cleanup removed the files. Eight Python suites ran 145 tests
including four platform skips. The benchmark boundary check passed. Native
AOT published with the existing MemoryPack.Core and ConfigurationManager
analysis warnings. No dependency or lockfile change was needed.

The [Linux and Windows three-node Local CI checks](https://github.com/SlimPlanet/SlimFaas/actions/runs/53044538248)
passed on the frozen code. No Linux capacity, Kubernetes capacity, independent
disk failure, sustained hardware endurance or multi-host performance result
is claimed here. The next qualification target is B on Linux and Kubernetes
with controlled storage and reproducible SSE controls. No mode was promoted
or removed.
