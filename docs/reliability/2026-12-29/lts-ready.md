# SlimFaas 1.0 LTS producer grouping at the Raft leader

**29 December 2026 · FAIL.** Keep [#643](https://github.com/SlimPlanet/SlimFaas/pull/643) in draft. We removed the experimental wake-up and retained its [patch and tests](ready/window.diff). The runtime, WAL defaults, retry policy and snapshot thresholds remain unchanged. The trial reduced steady Raft entries by about 2% at 32 KiB. Only five of twelve uninstrumented comparisons passed all checks.

## Same-size comparison

A is the retained runtime and B adds the local producer wake-up. Both used fresh 32 KiB WALs. Each workload used three native macOS ARM64 nodes, 4 KiB payloads, a 3 s warm-up and a 12 s steady interval at 1,900 scheduled submissions/s with 256 clients. The driver followed this with a single paced client using 100 ms spacing and a 1,000-message burst at concurrency 64. The two profiles differ only in the number of paced messages. Every steady HTTP and delivery check passed in these A/B runs.

| Steady workload | 60 paced messages A → B | Change | 600 paced messages A → B | Change |
| --- | ---: | ---: | ---: | ---: |
| Accepted/s | 1,898.35 → 1,898.62 | +0.01% | 1,898.44 → 1,898.68 | +0.01% |
| HTTP p50, ms | 11.07 → 10.88 | -1.71% | 11.07 → 10.95 | -1.04% |
| HTTP p95, ms | 24.16 → 18.78 | -22.25% | 20.59 → 19.41 | -5.71% |
| HTTP p99, ms | 46.41 → 26.54 | -42.83% | 30.42 → 28.31 | -6.94% |
| Arrival p95, ms | 93.02 → 42.24 | -54.59% | 47.51 → 44.34 | -6.66% |
| Arrival p99, ms | 152.79 → 59.90 | -60.79% | 68.01 → 62.41 | -8.25% |
| CPU ms/accepted | 1.540 → 1.514 | -1.67% | 1.544 → 1.516 | -1.80% |
| Peak RSS, MiB | 645.09 → 595.27 | -7.72% | 608.57 → 596.84 | -1.93% |
| Allocated bytes/accepted | 246,448 → 240,726 | -2.32% | 244,961 → 241,172 | -1.55% |
| Raft entries/accepted | 0.0838 → 0.0825 | -1.52% | 0.0843 → 0.0823 | -2.34% |
| Drain, s | 1.237 → 1.171 | -5.32% | 1.238 → 1.241 | +0.26% |
| Overall pairs passing | 2/4 | FAIL | 3/8 | FAIL |

These are [medians of runs](ready/medians.csv). In `short` the two reference arrival p99s were 68.39 and 237.20 ms. The two candidate runs both recorded 59.90 ms. The larger improvement is sensitive to one slow reference. In `continuous` the steady [median requests per entry](ready/transition.csv) rose from 2.24 to 2.51 while median producer requests increased from 4,330 to 4,715. A gain in grouping at the leader came with more producer submissions. The reduced number of entries alone does not justify the added coordination.

### Which checks failed

- **Short transition.** The second run's burst delivery p95 was 108.17 ms versus 95.43 and 81.58 ms in the two references (+13.35% and +32.61%). The third run passed against both. All four paced checks passed.
- **Longer paced interval.** Four comparisons exceeded the paced RSS limit by recording increases of 10.39% to 13.54%. One of these also failed normalized sync p99 (+24.83%). One other comparison failed the burst check with throughput down 19.06%, HTTP p95 up 11.96% and arrival p95 up 16.93%. These results include the full repeated block.
- **Controls.** Both short and all four longer [same-binary controls](ready/controls.csv) failed at least one check. The measurements do not establish that the code caused each regression. The controls also show why a single fast run is insufficient to qualify it.

### When the paced memory peak occurs

The [transition analysis](ready/transition.py) joins the benchmark's node samples to the closest three-node metrics scrape. In `continuous` all four candidate peaks occurred within 1.52 s of the first sample. One of the four references had a similar pattern. The largest scrape offset across the two profiles was 0.439 s. Exported values can also lag until a diagnostics refresh.

| Median across three nodes combined, MiB | Start A / B | About 6 s A / B | End A / B |
| --- | ---: | ---: | ---: |
| Working set | 525.2 / 588.4 | 526.9 / 502.5 | 501.5 / 468.0 |
| Committed memory at last GC | 255.5 / 237.4 | 255.7 / 233.1 | 231.1 / 200.4 |
| Applied WAL bytes since last snapshot request or restore | 10.2 / 88.7 | 4.4 / 0.6 | 1.8 / 1.5 |

The candidate's median paced peak was **588.61 vs 534.88 MiB (+10.05%)**. The high initial RSS coincided with more applied bytes since a [snapshot request](../../../src/SlimData/SlimPersistentState.cs). All six uninstrumented candidate runs and two of six reference runs started with more than 80 MiB combined. In each of these eight runs the counter fell below 1 MiB by the six-second sample and RSS fell by at least 70 MiB. All three nodes reported an entry-count trigger at both observations. This counter measures applied bytes. It gives no direct information about resident pages. The [per-run observations](ready/transition.csv) cannot attribute the RSS drop to a mapping, snapshot completion or heap reclamation. The guardrail uses the full interval including its initial peak.

## What the leader could take

The [previous WAL study](lts-wal-costs.md) found smaller groups on the faster WAL. For `countedShort` we added a [diagnostic overlay](ready/ready.py) to the same runtime on both sides. These are totals for two steady runs per geometry, with 22,800 accepted pushes in each run.

| Observation | 16 KiB | 32 KiB |
| --- | ---: | ---: |
| Committed entries | 1,881 | 3,770 |
| Requests at the start of the leader wait | 1,962 | 3,874 |
| Requests at the end of the wait and selected | 4,622 | 7,242 |
| Entries that gained requests during selection | 1,696 | 2,691 |
| Entries with at least two pushes still queued on producers at opening | 1,105 | 2,705 |
| Of those, at least two on one producer | 1,059 | 2,636 |
| Push observations at opening, including those blocked by a previous batch | 16,595 | 20,160 |
| Of those, blocked until the previous batch is acknowledged | 15,444 | 13,700 |
| Additional pushes admitted between producer drain and start of serialization | 37 | 89 |
| Items left after producer drain or requests left after leader selection | 0 | 0 |

The leader already took every request visible in the channel just before the first read. Neither the 16-request limit nor the producer's 512-operation limit was reached. The largest estimated producer group was 401,120 bytes against a 15 MiB limit. Another pass over the producer queue just before serialization would have found at most 0.20% more pushes at 32 KiB in these traces. This interval includes probe overhead. Even those additions might leave the number of entries unchanged.

The producer waits for the previous acknowledgment before it assigns another sequence. A pending push at window opening can belong to a producer that is busy, can still join the current entry, or can miss it. The [join](ready/join.py) counts an opportunity when a producer has queued operations, has no unacknowledged predecessor and its next request is absent from the selected IDs. Each sample represents one producer at one opening. The same operation may occur in multiple samples.

| Opportunity at opening | 16 KiB | 32 KiB |
| --- | ---: | ---: |
| Local producer free with work | 77 | 845 |
| Local producer missed selection | 48 | 521 |
| Of those, at least two pending pushes | 9 | 138 |
| Of those 48 / 521, the entire next request had arrived | 22 | 292 |
| Remote producers missed selection | 200 | 460 |

The 521 local observations divide into [104 and 417 across the two runs](ready/ready.csv). They include reservations, confirmations and other commands. They are an upper estimate of opportunities for a wake-up. The trace cannot guarantee that the producer was waiting on a deadline, that a local HTTP request could arrive before selection, or that a later entry would disappear. Remote producers cannot see the leader's window without extra communication.

Median steady delivery p99 fell from 506.91 to 73.13 ms with the diagnostic build. Two of four comparisons exceeded the steady Raft limit. All four failed paced CPU and the combined resource check, which includes burst and paced resources. The ratios shown in the resource row refer only to steady traffic.

## Experiment

The [trial and regression tests](ready/window.diff) use the existing 2 ms leader timer as a signal to the local unpartitioned producer. The leader starts the timer before notification. The signal skips a busy queue lock and a queue with no latency deadline. The producer uses the existing FIFO drain and clears the hint on that drain. A completed timer cannot force a new flush. The experiment leaves the serialized payload, HTTP request, sequence checks, retry identity, Raft commit and WAL flush path intact. It adds no timer, waiting period, setting or wire field.

Two manual-clock tests cover the first eligible FIFO prefix, byte limits, ordinary work without deadlines and a timer expiring behind an outstanding command.

## Evidence and scope

The [historical four-build comparison](../2026-12-28/lts-final.md#long-profile) and [streaming TTFB measurements](../2026-12-28/lts-final.md#http-admission) use different profiles. This study covers producer grouping on macOS only. It adds no streaming, Kubernetes, Linux or long fault qualification for [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) or [#615](https://github.com/SlimPlanet/SlimFaas/issues/615).

- The matrix ran serial ABBA blocks with fresh processes and state. Each B was compared with both enclosing As. Disagreement between those two verdicts for the same B triggered one full repeat. The [pair results](ready/comparisons.csv) retain all failures under `compare --criteria non-regression`. Limits remain 10% for throughput and latency, 20% for CPU, 10% for peak RSS and 2× for Raft entries per accepted message.
- The [run data](ready/http.csv) and [raw and normalized sync percentiles](ready/normalization.csv) include all 16 runs. [Schedule checks](ready/schedule.csv) recorded worst steady p99 dispatch lateness of 38.41 ms in the diagnostic build and 2.43 ms without probes. The fixed schedule measures response under this offered load. It cannot establish saturation throughput.
- [Checks](ready/checks.csv) matched 364,800 steady, 5,280 paced and 16,000 burst messages with one recorded delivery each. The 3,200 scale requests were separate. Of 6,667,329 journaled exchanges, 6,667,328 returned headers. The [single unknown](ready/unknown.csv) was a cancelled metrics GET. No mutation had an unknown outcome. There were no non-2xx responses or unclassified intents.
- The [replica ledger](ready/ledger.csv) reconciled 6,568 committed entries against [12 files](ready/nodes.csv). Every measured command had one local apply context and matching term, index, length, command counts and ordered producer IDs on all three nodes. The checks include [command types](ready/commands.csv), [mixed entries](ready/groups.csv), sequence gaps, retries and duplicate responses. Only the diagnostic binary wrote probes. Admission, selection and acknowledgment order use the same host's monotonic clock. Benchmark windows use UTC and count an entry at its local apply observation.
- [CPU and RSS](ready/usage.csv) cover the three nodes through drain, including background consensus and diagnostics. CPU is divided by accepted messages. [Subintervals](ready/segments.csv) use the closest process samples. Steady producer counts in [transition.csv](ready/transition.csv) match the exact Raft counters at both benchmark boundaries. Exporter refresh explains why the final matching scrape can follow the end of traffic.
- [Queue, GC and host samples](ready/windows.csv) show no swap, thermal warning, missing lease or leader change. The median sampled queue wait was 2.68 vs 2.81 ms in `continuous`. The exporter reports the most recent latency-sensitive wait per producer. These values cannot recover a per-message distribution. Allocations use nearby GC counter differences, which can miss part of a subsecond burst. [Per-node rates](ready/tiers.csv) include load-level changes.
- The [build manifest](ready/builds.csv) and [input hashes](ready/inputs.sha256) identify the binaries, controllers, source overlays and original file indexes. The checkout was `ec4eaa221ab07e904dd844af15d37d65c81152fd`. All products used runtime source `4e63871b67436d5210a934504bccc9d8abf838a1` with .NET SDK 11.0.101 and Release Native AOT. The trial adds only the runtime portion of the patch. The driver uses `741cd725a739364c57ac3bf77b61c9d6016db595` with the [fixed schedule](slots/driver.py). The archived source IDs are shared across overlays. Use the binary hashes and variant names to distinguish them.
- Raw evidence is pinned outside Git at `artifacts/lts-398-ready-20261229/<campaign>/http-attempt-<block>/<role>/workload` with host and node files alongside the campaigns. All three publication reports recorded zero evidence gaps. Verification checked 988 indexed files, including all 16 decompressed request journals, against the original SHA-256 values.

## Validation and reproduction

All 50 targeted tests and all 3,119 .NET tests passed with the patch. The [native restart check](refill/restart.py) accepted sync and async calls and matched a 99,527-byte value before and after restart through the gateway and each node on fresh 32 KiB volumes. The original SHA-256 was `76e45b88d23ae99875e1c83d96118bdeccd6d50bf1b582b86f6b53dc74787b2d`. All 3,117 tests passed after removing the patch. Seven offline tests cover the joins, counter alignment, malformed evidence and clock boundaries. Platform validation passed 61 checks and the benchmark boundary suite passed ten. The site passed 17 tests and exported 24 pages. The existing page-data warning for `/benchmarking` remained at 132 kB against 128 kB.

Run the [reproduction script](ready/reproduce.sh) from the repository root on an idle Apple Silicon Mac with the pinned SDK and enough space for the retained source archives. Use a fresh absolute directory. Each campaign returns its matrix exit status. Inspect the completed results even when a guardrail fails. Check the [retention rules](../../../.agents/skills/slimfaas-benchmarks/references/campaign-rules.md) between runs.

```bash
here=docs/reliability/2026-12-29/ready
mkdir -p artifacts
export W="$(mktemp -d "$PWD/artifacts/ready.XXXXXX")"
python3 -B "$here/test_join.py"
bash "$here/reproduce.sh" prepare
bash "$here/reproduce.sh" countedShort
bash "$here/reproduce.sh" short
bash "$here/reproduce.sh" continuous
python3 -B "$here/transition.py" "$W/short" "$W/continuous" > "$W/transition.csv"
```

## Next decision

Keep 32 KiB experimental. The next measurement should distinguish file-backed WAL pages from anonymous memory across the first six seconds of paced operation. Align process memory samples with snapshot request, durable completion and WAL segment retirement on each node. Repeat on the retained build and a second platform before considering a size change. Preserve the 500-entry and 32 MiB thresholds and the current durability policy.
