# Function activity during reductions

[Review 6407988501](https://github.com/SlimPlanet/SlimFaas/pull/616#pullrequestreview-6407988501)
covers the second round of [PR #616](https://github.com/SlimPlanet/SlimFaas/pull/616).
The reference was `0b741134`. The measurements below use runtime `b9410052`.
Both use **B**, the grouped read with the regular checkpoint interval.
A final review found that selecting the runtime by its declared ports
lost `Started` on a single-container gateway with no declared ports.
Membership requires this flag. A failing discovery test reproduced the
regression. Commit `81e6c86b` keeps the only container in that case.
This Kubernetes-only follow-up is outside the Local timing and kind runs.
The [first review](activity-review.md) and [original comparison](function-activity.md)
have different baselines.

## Reproductions

| Finding | Evidence at the reference | Current behavior and cost |
| --- | --- | --- |
| [Late demand](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4975529903) | A fast first peer, a paused second reply and an intervening admission report, durable append, replaced scrape or expired sample each let a stale zero through. High impact on busy targets. | Recheck candidates with one fresh demand snapshot after the shared wait. Preview uses the existing policy calculation without recording another recommendation. Two peers still receive two GETs in total. |
| [Changed workload](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4975529913) | Changing the minimum, removing a target or adding a caller during the wait each left a stale reduction. This requires a concurrent inventory change. | Use the current configuration and dependency graph. A new inventory with equivalent inputs still permits zero. Another local call between two dispatches cancels the second reduction. |
| [Committed end](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4975529919) | A follower stopped reporting after commit. A leader with an older valid view immediately sent zero. A global marker could also clear unrelated names. | Compare each name to its applied tick and consult the leader's applied state as an additional veto. Two histories prove no reduction at 4,999 ms and reduction at 5,001 ms. No new read barrier or write. |
| [HTTP publication](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4975529930) | Seven HTTP method cases had no active call. An isolated publisher lost a 12 s delivery. | Count each target until its send returns or fails, including after publisher cancellation. Reuse the synchronous active-call counter and keep the WebSocket heartbeat. |
| [Sidecar first](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4975529945) | Both opposite combinations of sidecar and runtime status selected the wrong container. An unready gateway can still serve SSE. | Resolve the runtime once for ports and status. Query unknown startup status conservatively. No additional discovery request. |
| [h2c first](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4975529960) | The private GET failed on a real HTTP/2-only cleartext listener. Every attempted reduction could stall for this port order. | Reuse the cached protocol negotiation used by admission. Kestrel observed HTTP/2, HTTP/1.1 and HTTP/2 with automatic and explicit ports. The resolver excludes Raft. A separate local Kestrel smoke test with a pinned temporary certificate negotiated HTTP/2 over TLS on the private port. |
| [Streaming p99](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4975529968) | The prior warm runs never exercised the new GET. They could not establish its cost. | Keep both routes separate, verify the peer counter during repeated reductions and report the full distribution of runs. No change to SSE delivery based on a timing hypothesis. |

The six runtime findings were reproduced. The seventh identified missing performance coverage. The asynchronous peer wait, release marker and use of startup status to
exclude peers were introduced in #616. The parent already had timestamp-only
activity, order-dependent pod mapping, and HTTP event heartbeats without a
per-delivery lifetime. The new check exposed these limitations. The h2c
failure affects the new GET through the existing scaling client.

[Scaling regressions](../../../tests/SlimFaas.Tests/Scaling/ActivityScalingTests.cs),
[discovery tests](../../../tests/SlimFaas.Tests/Kubernetes/KubernetesRuntimePortsTests.cs)
and [publication tests](../../../tests/SlimFaas.Tests/Endpoints/EventEndpointsTests.cs)
exercise these boundaries. The additional validation runs only for proposed
reductions. It scans the current inventory, then recalculates only those
targets. For many simultaneous reductions, the existing per-target lookup
of direct dependents can still take quadratic time. The HTTP fan-out depends
on gateway count. There is no coordination per user request or SSE event.

## Three-node fault checks

The managed Linux ARM64 cluster used three kind nodes, three persistent
gateways, ten functions, a five-second idle interval and no admission.
Each row began with the affected workload at zero. The same Kubernetes
controller recorded desired replicas and required application-level completion.

| Fault | Outcome |
| --- | --- |
| Isolated publishing follower | A different gateway woke the subscriber. The reference requested zero 5.736 s into the fault, the pod disappeared, and the sender logged a failure. With the fix, desired replicas stayed at one, the subscriber logged completion and zero followed cleanup by 4.06 s. |
| Isolated SSE follower | The 12 s stream reached its terminal event while barriers stalled. All three rejoined. Zero followed cleanup by 6.02 s. |
| Outbound Raft blocked for 8 s | Heartbeats could still arrive. Synchronization stalled, then resumed. The SSE finished and zero followed by 6.24 s. |
| Isolated leader | A replacement took the lease during the stream. The SSE finished, all nodes rejoined and zero followed cleanup by 4.54 s. |
| Delayed private check | A targeted packet drop on the follower coincided with a check. A new SSE reached the backend 222 ms after detection and completed without a reduction. Raising the idle minimum to one after the stream held it past eight seconds. Restoring zero allowed sleep. |
| Permanent removal | After deleting the third gateway, both survivors reported two voting members. A new GET woke the worker. Desired replicas returned to zero 6.43 s after the response. |

Cleanup and polling times cannot date the last application byte. The packet
drop test cannot tell whether the delayed GET succeeded before its deadline.
The controlled last-reply tests explicitly complete it successfully. In the
separate three-gateway Native AOT admission test, Local admitted nine concurrent
streams with seven slots. Strict held seven, returned two 503s, and delivered
the queued 202 once after failover. These observations supplement the unchanged
SlimData durability tests. They do not prove exactly-once processing.

Use the [previous kind setup](activity-review.md#three-node-fault-checks) and
run [activity-partition.py](scripts/activity-partition.py) with
`during-check` in addition to `partition`, `slow` and `election`. It changes
only the labelled test deployment and removes the transient network rules.
For `publication`, set the same five-second timeout on `idle-2`, subscribe
it with `SlimFaas/SubscribeEvents=Public:review`, and set
`SlimFaas/Configuration` to
`{"DefaultPublish":{"HttpTimeout":30,"TimeoutRetries":[]}}`.
Publish a disposable copy of Fibonacci with this route beside
`/tour/events` in `AdmissionTour.cs`. Mount it for `idle-2` only. Delaying
headers matters because the publisher returns when the send completes.

```csharp
app.MapGet("/tour/subscriber", async () =>
{
    using var active = depth.TrackInProgress();
    Console.WriteLine("subscriber started");
    await Task.Delay(12000);
    Console.WriteLine("subscriber completed");
    return Results.NoContent();
});
```

## Native AOT comparison

[Individual runs and result hashes](activity-second-review.csv) include two
blocks per workload. Each block used reference, candidate, candidate,
reference, serially, with fresh state. Block one ran cycling before warm.
Block two reversed the workload order. We repeated both because the first
block had a high warm CPU result and wide variation in streaming p99.

Three osx-arm64 gateways served 100 functions. A managed Linux ARM64 driver
ran in a two-CPU Podman container, reaching the host via
`host.containers.internal`. The VM shares the physical machine. Every run
scheduled 1,200 starts at 80/s, with concurrency capped at 256. The four
routes were Hello, async enqueue, SSE GET and Chat POST in equal numbers.
Both streaming responses lasted three seconds. All 19,200 requests succeeded,
including 4,800 distinct queue IDs with verified worker receipts and no
missing, duplicate or corrupt delivery. The three nodes retained process
identity and had zero observed apply lag at the outer boundaries.

A kept the worker warm. B also woke two idle functions twice each, targeting
offsets of 0, 3, 8 and 11 s from the first receipt. A repeat wake waited for
the previous cycle to finish. Each required a real Hello response, positive
readiness, then zero requested and ready replicas, sampled every 200 ms.
The two-second timeout is a minimum. The idle time below runs from the
response to observing zero. All 32 cycles completed. These scenario labels
are independent of the grouped-read variant, which stayed B throughout.

The table reports arithmetic means of four run-level measurements **per
binary per scenario**. Latency triplets are p50 / p95 / p99 in milliseconds.
Each route contributes 300 samples per run. Times to first byte measure
receipt of the first body byte.

| Metric | A warm before | A warm after | B cycling before | B cycling after |
| --- | ---: | ---: | ---: | ---: |
| CPU ms per driver request | 7.640 | 8.880 | 8.891 | 8.664 |
| Managed allocated bytes per driver request | 377,095 | 392,209 | 402,034 | 394,677 |
| Peak aggregate RSS MiB | 415.66 | 421.85 | 417.42 | 419.07 |
| Requests/s | 66.738 | 66.729 | 66.742 | 66.740 |
| Completion | 1514.0 / 3005.6 / 3010.8 | 1515.7 / 3005.9 / 3011.0 | 1519.3 / 3005.8 / 3010.8 | 1519.2 / 3006.1 / 3012.6 |
| SSE GET first byte | 2.36 / 4.90 / 8.70 | 2.51 / 5.33 / 10.56 | 2.43 / 5.81 / 11.24 | 2.40 / 6.27 / 13.02 |
| Chat POST first byte | 2.24 / 5.08 / 12.23 | 2.41 / 5.56 / 11.86 | 2.26 / 4.91 / 9.08 | 2.36 / 5.97 / 14.30 |
| Mixed streaming first byte | 2.31 / 5.01 / 10.64 | 2.46 / 5.54 / 11.61 | 2.32 / 5.42 / 11.20 | 2.38 / 6.02 / 14.96 |
| Peer checks per run | 0 | 0 | 9 | 8.5 |
| Raft HTTP requests | 2,154.75 | 2,193 | 2,183.5 | 2,186 |
| Raft entries | 906.25 | 910.5 | 903.75 | 910.5 |
| WAL bytes | 1,413,159 | 1,414,631 | 1,428,470 | 1,429,143 |
| Wake s | — | — | 2.715 | 2.849 |
| Return to zero s | — | — | 6.073 | 5.308 |

The CPU denominator is 1,200 completed driver requests. Resource counters
include background work, probes, queue drain and the extra wake/status work
in B. The driver reports sampled aggregate gateway RSS, CPU, Raft entries
and the delta in WAL bytes since snapshot. Outer scrapes bracket the driver
and any remaining cycle time. They provide the three-process managed
allocation delta (`system_runtime_dotnet_gc_heap_total_allocated`), activity
checks and Raft HTTP request counts. The latter count calls, excluding wire
byte totals. An absent peer-check series on fresh warm processes is shown as
zero. Peak RSS excludes workers and the VM. Paced throughput includes stream
completion and gives no saturation limit.

### Reading the adverse results

* Compare each candidate with both surrounding references. No comparison
  crossed the 10% throughput or completion p99 limits, 10% RSS limit or
  2× entries per message limit. Warm CPU crossed +20% against both controls
  in one run and only one control for each candidate in the repeat.
  Individual warm comparisons ranged from −6.2% to +43.7%. Cycling CPU
  stayed within the limit. The mixed scenario has no automated TTFB gate.
* Raw warm CPU rose **16.2%**. The [driver](../../../benchmarks/SlimFaas.Benchmarks/Application/AdmissionRunner.cs)
  waits for refreshed zero-queue diagnostics on all gateways. Resource windows
  averaged 21.32 → 23.89 s warm and 25.04 → 23.76 s cycling. A diagnostic
  interpolation of each process CPU counter at the start and end of the
  roughly 18 s send phase gives 6.84 → 7.65 ms per request warm (+11.8%)
  and 7.37 → 7.40 cycling (+0.4%). This excludes part of delivery and does
  not replace raw CPU. A repeat on independent hosts with fixed resource
  windows and CPU profiles is warranted.
* Warm SSE p99 moved −11.9% in block one and +61.4% in block two
  (+21.4% overall). There were no activity GETs. Warm Chat moved −3.0%
  overall. With cycling, SSE rose 15.9% and Chat rose **57.5%**.
  Cycling Chat increased in both blocks (+72.0%, +42.1%). The largest
  candidate p99 was 23.93 ms. The signal deserves investigation even though
  one candidate measured 8.28 ms.
* Mean cycling Chat p99 to headers was 9.07 → 14.30 ms. The p99 of each
  request's remaining delay from headers to body was below 0.05 ms on
  average for both streaming routes in all four groups. Profiling should
  start before response headers, including driver scheduling, VM transport,
  gateway dispatch and worker startup. These data cannot isolate a cause.
  The warm CPU and streaming tails remain **inconclusive for merge**.

### Slow follower diagnostic

A [separate four-run block](activity-slow-peer.csv) used the same cycling
workload and binary order. A controller verified the gateway PID, parent,
process group, executable and manifest. About 1.9 s after each wake it
suspended one follower for roughly 0.8 s, polled the leader's peer-check
counter and resumed the process in a cleanup block. Only two of 16 pauses
overlapped a detected check start, one per binary. A check can also start
between polls. This fault affects public traffic, diagnostics and Raft.

All 4,800 requests, 1,200 verified receipts and 16 wake-to-zero cycles
completed. Mean checks were 10 → 9 and return to zero took 6.075 → 6.080 s.
SSE first-byte p99 reached 624 → 669 ms and Chat 650 → 654 ms. Raw CPU
rose 9.7%, sampled RSS 5.9% and completion p99 0.5%. Individual CPU and
RSS comparisons crossed limits against the lower second reference. These
fault runs are diagnostic only. They cannot measure the isolated cost of
a slow activity GET. The targeted Kubernetes drop and deterministic
last-reply tests above exercise that boundary directly.

### Reproduce the comparison

Use .NET SDK 11.0.101. Publish each clean runtime export with
`dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 -p:SkipClientAppBuild=true -p:IlcGenerateDgmlFile=false -p:DebugType=none -p:DebugSymbols=false -p:IlcGenerateDebugInfo=false -p:StripSymbols=true -o native`.
Publish Fibonacci once for the host and the benchmark driver once for
Linux ARM64 with `--self-contained false -p:UseAppHost=false`. Mountable
output paths and a locally available ASP.NET image are required. Set
`before`, `after`, `worker`, `driver` and `out` to the two executables,
the two DLLs and a fresh output directory.

```bash
set -eu
run_block() {
  block=$1
  shape=$2
  shift 2
  ordinal=0
  for runtime in "$before" "$after" "$after" "$before"
  do
    ordinal=$((ordinal + 1))
    python3 .bin/run-activity-comparison.py --runtime "$runtime" \
      --worker "$worker" --driver "$driver" --sequence B --functions 100 \
      --messages 1200 --driver-image mcr.microsoft.com/dotnet/aspnet:11.0.1 \
      --output "$out/$block/$shape/$ordinal" "$@"
  done
}
run_block matrix cycling --cycle-idle
run_block matrix warm
run_block repeat warm
run_block repeat cycling --cycle-idle
```

The recorded runs used the controller's `execute` function with repetition
numbers one and two per binary and separate campaign roots per binary.
The commands use one root per ordinal. Run the driver's `report --campaign`
on each root separately. Compute route percentiles by sorting `FirstByte`
per route and linearly interpolating at (count − 1) × percentile, then
average the per-run values. Each run retains the driver result, process
snapshots, boundary scrapes and time series of wakes and returns to zero.

| Input | SHA-256 |
| --- | --- |
| Native reference | `f77a2232b9fd164c241d87b39f76ada2acc62663212cdf215348b57959f889ef` |
| Native candidate | `8e6d97f71561949602b9030191a60c8de9acf390cee72807481a99d923c85e0b` |
| Worker | `3ce3089049b0dfb07b56c742c028009c5c801d18d08e5fc1554480daab83883b` |
| Driver | `8032fb47729d175712daeb2d23f4dcd5528e749e64a9f41fb1630d65afd6a4a6` |
| Driver image | `be515be1257e054ad8abb694b34a2bbf5be4709fbc412bc427d2c1e214e116a2` |
| Controller | `d9e9cdaaee061adc059a6e41c1f36fbc2467ca7503b621c2ebc792f9019f78d6` |
