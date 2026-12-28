# SlimFaas LTS performance follow-up, 28 December 2026

The [subsequent qualification report](lts-qualification.md) covers the Local fixes, longer memory tests, new HTTP comparisons and Kubernetes recovery.

**Keep the LTS performance gate open.** Five of eight HTTP comparisons failed. The longer tests reproduced a smaller throughput drop under Local admission and three streaming requests returned 503. All eight HTTP comparisons had usable Raft data. All measured asynchronous messages were accounted for.

This follow-up to the [0.94.0 check](lts-performance.md) addresses [#398](https://github.com/SlimPlanet/SlimFaas/issues/398). It isolates [#642](https://github.com/SlimPlanet/SlimFaas/pull/642) on a common .NET dependency set. The earlier comparison with the published release stands separately.

## What failed at 4 KiB

The driver ran two blocks on three native local gateways. Each block used fresh processes in the order reference A1, candidate B2, candidate B3, reference A4. Each role ran direct HTTP, synchronous proxy and asynchronous enqueue at concurrency 16 for 60 seconds each after five seconds of warm-up. It also sent 100 messages at 100 ms intervals, a 1,000-message burst at concurrency 64 and 200 scaling requests. The paced and burst tests are fixed-count controls.

The non-regression comparator checked each candidate against both references, with unchanged limits of 10% for throughput and latency, 20% for CPU per message, 10% for RSS and 2× for Raft entries per message. The first block disagreed on which checks failed across the two references, triggering one complete repeat.

| Pair | Block 1 | Block 2 |
| --- | --- | --- |
| A1 vs B2 | FAIL, paced CPU +51.82% | PASS |
| A1 vs B3 | FAIL, added sync p99 +10.46%, paced CPU +51.80%, paced HTTP and arrival p95 +40.33% and +29.68%, burst HTTP p95 +11.48% | PASS |
| A4 vs B2 | FAIL, burst arrival p95 +15.24% | PASS |
| A4 vs B3 | FAIL, paced HTTP and arrival p95 +41.40% and +33.91%, burst HTTP p95 +21.35% | FAIL, burst arrival p95 +10.37% |

The only miss on the repeat was 137.85 ms against 124.90 ms for burst arrival p95. In block 1, paced CPU was 31.68 ms per message on A1 and 45.04 on A4, with both candidates at 48.10 or less. This reference spread changes the CPU verdict. The [pair results](follow-up/comparisons.csv) include a combined async resource flag that also covers the paced and burst cases.

### Steady traffic

Each value is the mean of four independent role results per build. Throughput counts successful requests or accepted messages per second. Async delivery throughput uses the window through drain. Latencies are means of per-run percentiles. The comparator evaluates individual pairs.

| Measurement | Reference | Candidate |
| --- | ---: | ---: |
| Direct requests/s | 19,298.8 | 19,288.2 |
| Direct p99, ms | 1.423 | 1.380 |
| Sync requests/s | 6,515.1 | 6,515.1 |
| Sync p99, ms | 3.277 | 3.298 |
| Sync p99 minus direct p99, ms | 1.854 | 1.917 |
| Async accepted/s | 1,139.1 | 1,147.6 |
| Async delivered/s | 1,112.6 | 1,119.7 |
| Async HTTP p99, ms | 24.688 | 23.878 |
| Async arrival p99, ms | 62.749 | 62.831 |
| Async CPU ms per accepted message | 2.010 | 2.001 |
| Async mean peak RSS, MiB | 515.7 | 520.2 |
| Async composite Raft entries per accepted message | 0.1242 | 0.1240 |

The raw sync p99 increased 0.62% on average. In the one failing sync pair it went from 3.307 to 3.366 ms. The direct p99 fell from 1.533 to 1.406 ms, so the difference between the two percentiles rose from 1.774 to 1.960 ms. Separate request windows make this difference sensitive to variation in the direct control.

The [40 measurements](follow-up/http.csv) include CPU, sampled process working set and drain windows. CPU and RSS cover the three runtime nodes and exclude the supervisor, functions and load generator. The direct row therefore records background gateway work. CPU is per successful request or accepted message. Async CPU includes delivery drain. RSS is the maximum of simultaneous node sums sampled at about 500 ms intervals. Background probes and consensus remain active.

All 557,686 measured async messages across the three shapes had one observed delivery each. The [run checks](follow-up/checks.csv) show 1,600 accepted scaling requests and no scaling timeouts. Of 14,051,794 journaled HTTP exchanges, 14,051,791 returned HTTP/1.1 success headers and three cancelled GETs to `/metrics` on A1 of block 1 had unknown outcomes. No application exchange had an unknown outcome.

## Raft counters and internal files

On the historical burst, the leader's diagnostic CPU advanced to 77.009914 s at 10:03:03.216 UTC while the composite Raft counter still read 3,027. The independent scrape at 10:03:04.155 saw 3,070 at the same diagnostic CPU value. The exporter previously published CPU before Raft. A scrape could also span a refresh.

The [runtime](../../../src/SlimFaas/Workers/SlimDataDiagnosticsWorker.cs) now publishes diagnostic CPU after the queue and Raft gauges. The [collector](../../../benchmarks/Common/ClusterResourceMonitor.cs) confirms both boundaries with a separate scrape after every node advances. It checks node identity and monotonic counters again and preserves genuine zero deltas. The final confirmation occurs outside the timed CPU and RSS window. The eight new burst deltas ranged from 45 to 49 composite entries, including background work. The original missing evidence remains inconclusive.

A separate instrumented candidate repeated the 2 MiB control for three seconds at concurrency 16 after one second of warm-up. It logged monotonic time, process ID and file ID before an automatic pull, on failure, at terminal cleanup and after local deletion. Of 624 distinct internal files traced, 439 automatic pull warnings occurred after deletion of the corresponding dispatching replica's copy. In 438 cases deletion even preceded the pull. The one range warning also followed deletion. All 460 measured 2 MiB async requests had one observed delivery each, with no failures. This establishes a cleanup race for these warnings. Other missing files still warrant investigation. Tracing was absent from timed comparisons.

## Local admission and streaming

**FAIL for the mixed workload.** Four runs used three gateways, three workers and 32 clients. Each run warmed up with 2,400 requests and measured 60,000 requests split equally between ordinary GET, SSE, streaming chat POST and durable async POST. Both streams used 50 ms delay. Load lasted 71–76 seconds per run. CPU and RSS include asynchronous drain, with resource windows of about 130 seconds.

| Run | Successes/s | HTTP 503 | p99 ms | Streaming first byte p99 ms | Mean admission wait when queued, ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| A1 | 842.4 | 0 | 95.5 | 67.2 | 12.84 |
| B2 | 788.8 | 2 | 151.6 | 119.7 | 24.91 |
| B3 | 800.6 | 0 | 139.2 | 104.5 | 20.41 |
| A4 | 822.7 | 1 | 123.8 | 95.2 | 17.35 |

The candidate averaged 794.7 successes/s against 832.6 (−4.55%). Both candidate runs were slower than both references. Mean waiting time spread over all requests increased from 3.19 to 4.63 ms. Average telemetry age stayed close (157.7 and 156.5 ms). The candidate's ordinary GET and both streaming routes showed higher p99s, including time to first byte. The mean async acknowledgement stayed near 21 ms. These observations point to waiting before response headers. They do not identify which change in #642 caused the additional wait.

All three 503s were chat POSTs. The logs show `DispatchInvalidatedException` before application transmission. The [admission check](../../../src/SlimFaas/Admission/HttpAdmission.cs) revalidates the target, policy, capacity and term. These logs do not distinguish which condition changed. The one-attempt safety check remains enabled. Independent worker journals matched all 60,000 async queue IDs, functions, lengths and SHA-256 values with one start and completion per ID.

The controller stopped on B2's failure. After inspection it resumed with B3 and A4 using the same inputs. B2 and A4 retain their failed status and lack a post-run manual scrape. The [run summaries](follow-up/admission.csv), [route latencies](follow-up/local-paths.csv) and [admission counters](follow-up/local-pressure.csv) use the driver's recorded samples and boundaries, including those two failed runs. No successful retry replaced either result.

## Queue memory after drain

**Observed on the candidate.** The same three processes completed nine gated fills and drains with 128-byte payloads, concurrency 32 and Strict admission. Each node had to report the target depth before receiver release and zero after drain. All 49,500 messages matched the independent receipt journal. No forced collections were requested.

| After draining 10,000 messages | RSS MiB | Managed heap MiB | GC committed MiB |
| --- | ---: | ---: | ---: |
| First series, 15 s later | 585.0 | 126.5 | 273.2 |
| Second series, 15 s later | 690.8 | 154.8 | 327.0 |
| Third series, 15 s later | 749.7 | 137.7 | 331.8 |
| Third series, 60 s later | 750.7 | 77.8 | 331.8 |

Aggregate RSS started at 320.2 MiB and peaked at 757.9 MiB. Live process working sets and periodic managed heap estimates measure different things. GC committed bytes describe the last collection. The queue emptied every time and the state payload gauge returned to its starting value, yet RSS continued to grow. The [cycle samples](follow-up/queue-cycles.csv) cannot establish a leak or a stable plateau. A longer run with object retention and native memory attribution is still needed for [#615](https://github.com/SlimPlanet/SlimFaas/issues/615).

## Build identity and replay

The host ran macOS 26.7.3 on an Apple M4 Pro with 14 CPU cores and 48 GiB RAM. Both products used .NET SDK 11.0.101 and Native AOT for `osx-arm64`. The common driver and managed Fibonacci worker used Release builds. The campaigns ran serially on isolated local ports and fresh persistent directories. Other host services remained active. No external clock calibration was performed.

The candidate was [4624041a](https://github.com/SlimPlanet/SlimFaas/commit/4624041a50ce859fbe344e70d415bd1fe7cfa220), based on #642 at `07d20cb8`. The local reference `799f604499f5c5113c6f138c7901cb85a81fe40e` used [bfa2de56](https://github.com/SlimPlanet/SlimFaas/commit/bfa2de56261d5f04fe8eb426d6f74da61f47dad8) plus only the central package changes and the marker ordering fix. The comparison cannot isolate the effect of upgrading dependencies because both builds include that upgrade.

| Input | SHA-256 |
| --- | --- |
| Reference SlimFaas | `4b7be7bb4b5221ce0b27208c4c00a0f368a52723509cde353401eb66391c7358` |
| Candidate SlimFaas | `d7e26005b2d77816edd0f0b7d28552fe8eb543901d63a446c4ed5d33a55068aa` |
| File diagnostic only | `2f0b9212959d42062baebe0374a8e6bdadad50ed468b3828fa4ad64103eefd69` |
| SlimFaas.Benchmarks.dll | `829d221f3acd2d5c93b8784019918b75477d309b6a6283c9f5ead36e2a538d28` |
| Fibonacci.dll | `971f8ccfa5564dbcb3767d7f4a92ca90f62444e3acba5cecfa3461b5f37e7ae8` |

Start in a clean checkout of `4624041a`. Use a fresh output directory and record the local reference commit created by the replay. The reference hash depends on local commit metadata.

```bash
set -eu
export R="$PWD/artifacts/lts-398-followup-replay"
export D="$PWD/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll"
mkdir -p "$PWD/artifacts"
mkdir "$R"
git worktree add --detach "$R/refsrc" bfa2de56
git diff e0b9ada5 4624041a -- Directory.Packages.props src/SlimFaas/Workers/SlimDataDiagnosticsWorker.cs |
  git -C "$R/refsrc" apply --index -
git -C "$R/refsrc" commit -s -m "build: match LTS dependencies and diagnostics for local comparison"
(cd "$R/refsrc" && dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 -p:SkipClientAppBuild=true -o "$R/before")
dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 -p:SkipClientAppBuild=true -o "$R/after"
dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true
dotnet build tools/SlimFaas.MemoryLab -c Release -p:SkipClientAppBuild=true
dotnet publish samples/Fibonacci -c Release -p:PublishAot=false -p:PublishTrimmed=false --self-contained false -o "$R/worker"
python3 - <<'PY'
import json, os, subprocess
from pathlib import Path
r = Path(os.environ["R"])
driver = os.environ["D"]
def commit(path):
    return subprocess.check_output(["git", "-C", str(path), "rev-parse", "HEAD"], text=True).strip()
config = dict(environment="macos", before=str(r/"before/SlimFaas"), after=str(r/"after/SlimFaas"),
    before_commit=commit(r/"refsrc"), after_commit=commit(Path.cwd()), benchmark=driver,
    memorylab=str(Path.cwd()/"tools/SlimFaas.MemoryLab/bin/Release/net11.0/SlimFaas.MemoryLab.dll"),
    compare_command=["dotnet", driver],
    workload_args=["--duration", "60", "--warmup", "5", "--repetitions", "1",
                   "--payload-bytes", "4096", "--concurrency", "16"])
(r/"config.json").write_text(json.dumps(config, indent=2))
PY
status=0
caffeinate -i python3 .bin/run-platform-matrix.py --config "$R/config.json" --blocks http --output "$R/http" || status=$?
dotnet "$D" report --campaign "$R/http" --output "$R/http/publication.md"
echo "Matrix exit code $status"
```

For Local use the [mixed traffic procedure](lts-performance.md#mixed-traffic-and-managed-control) with the two replay build IDs, `--mode Local --warmup-messages 2400 --messages 60000`. Run A1, B2, B3 and A4 with separate outputs. Preserve the driver's JSON and supervisor logs even when it exits with a failure.

For memory, use the [backlog fixture](../../../.bin/run-admission-backlog.py) once and keep the three nodes alive. Configure the receiver's journal and release paths under a common `current` symlink. Atomically switch the link to a fresh directory with an empty `receipts` subdirectory before each invocation of `features --scenario http-async --functions chaos --concurrency 32 --payload-bytes 128 --drain-timeout 300`. Point `--output` and `--receipts` at that directory and its journal. Run `--messages` 1000, 5500 and 10000 three times in order, incrementing `--repetition`. Keep the fixture's snapshot thresholds of 1,000,000 entries and 1 GiB. Sample all three `/metrics` endpoints about every 500 ms during work and every second during idle. Allow 12 seconds initially and 15 seconds after each drain, extending the last cooldown to 60 seconds. Move the symlink outside the campaign before reporting to avoid counting the last result twice.

The measurement host retains `artifacts/lts-398-followup-20261228/` with the reference and trace patches, controller inputs, supervisor logs, journals, WAL and state. The `diagnostic`, `http`, `cycles` and `mixed` directories contain offline reports. All 12,160 indexed files passed SHA-256 verification. The first cycle export included an alias of the final result and is retained separately. The published rows use only the nine distinct runs. All campaign processes have stopped.

These results cover a local subset of [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) and [#594](https://github.com/SlimPlanet/SlimFaas/issues/594). They leave Kubernetes recovery, long-duration stability and formal LTS qualification open.
