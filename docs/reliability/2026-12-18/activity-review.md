# Activity reconciliation after review

[PR #616](https://github.com/SlimPlanet/SlimFaas/pull/616) keeps B, the
grouped read already present in #614. This follow-up compares the reviewed
commit `836f9975` with the production fix `032b6ffd`. The [original comparison](function-activity.md)
measures a different change, from per-key reads to grouped reads.

The [second review](activity-second-review.md) tests later changes,
including repeated reductions during streaming. The results below describe
the earlier commits only.

## What failed

| Review | Reproduction on the reviewed code | Change |
| --- | --- | --- |
| [Isolated follower](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4974770590) | The majority repeatedly read the same committed tick. A stream was cut twice. #614 already relied on timestamps for functions without admission. | Check for active and pending calls on serving gateways only when a pass proposes a reduction. |
| [Stalled write](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4974770610) | A pending write left both tokens valid. After eight seconds the new view still allowed two reductions. A separate test expired the tick of a local stream with a fresh view. | Check local in-flight calls and expire the view by monotonic age since the start of its successful pass. Renew even for the same names. |
| [Concurrent invalidation](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4974770619) | Invalidating the view in the wake callback still allowed the next reduction. | Check identity, freshness and relevant local activity again after waiting for peers and before dispatch. |
| [Activity inputs](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4974770630) | Adding an uncovered API let its cache scale down. Both direct dependency and inventory-wide preview tests failed. | Hold affected targets in live scaling and preview. Include callers of direct dependencies and every function for the global maximum. A separate idle target can still reduce. |
| [Scrape boundary](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4974770641) | A synthetic sample with 10 barriers and 900 keys failed for 100 functions. | Retry a one-pass discrepancy, retain split scrapes and reject persistent mismatches. |
| [Late POST](https://github.com/SlimPlanet/SlimFaas/pull/616#discussion_r4974770649) | One page for ten requests passed when the stream count stayed unchanged. | Count failures and fallbacks directly in the disposable probe and reject affected windows. |

The first four findings concern safety gaps in the timestamp approach.
The reviewed version of #616 introduced a view with incomplete lifetime,
revocation and coverage checks. The parent lacked that safeguard. The last two
findings affect the experimental tools introduced in this PR.
[Scaling tests](../../../tests/SlimFaas.Tests/Scaling/ActivityScalingTests.cs)
cover loss and restoration of evidence, including wake while a write is
pending, the expiry of a late result and the removal of an unreachable peer.

## Three-node fault checks

The managed Linux ARM64 runs used three kind nodes, three persistent
gateways, ten functions, no pod admission and a five-second timeout for
`idle-1`. A GET woke the function from zero on a follower. The controller
waited for the backend gauge to show the 12-second SSE in progress before
dropping TCP requests to port 3262 in the target pod's network namespace.
The other ports stayed open. The controller sampled the Deployment's
**requested** replica count and required the terminal SSE event.

| Runtime and fault | Observed during the stream | Recovery |
| --- | --- | --- |
| Reviewed, follower isolated twice | First zero at 5.75 and 6.42 s. Both streams ended with `INTERNAL_ERROR`. In the first run the follower still reported consensus while its barrier count was flat. | Removing the rules allowed it to rejoin. |
| Fixed, follower isolated | Desired count stayed at one, barriers stalled, terminal event received. | Barriers resumed, all members rejoined and zero was observed after 5.11 s. |
| Fixed, outbound Raft blocked for 8 s | Inbound heartbeats were permitted, barriers stalled then resumed, desired count stayed at one, terminal event received. | Rejoined and zero observed after 5.68 s. |
| Fixed, leader isolated | Another gateway acquired a lease during the stream, desired count stayed at one, terminal event received. | Rejoined and zero observed after 4.04 s. |

The recovery intervals start after observing stream completion and cleaning
up rules. They include polling and membership checks. They do not measure
the exact idle timeout. The slow network test blocks synchronization. The
unit test separately holds a checkpoint write open with a controllable clock.
Finally we reduced the gateway StatefulSet from three to two, waited for
pod deletion and two voters on both survivors, woke `idle-1` again and
observed zero 6.43 seconds after the successful GET.

To reproduce, use the [Kubernetes setup](function-activity.md#reproduce-kubernetes)
with the unpatched production binary in `$share/runtime`, Podman and a dedicated
kind cluster named `activity611-*`. Use a fresh namespace and fresh state.
Only create the cluster resources. The benchmark Job is unnecessary here.

```bash
scripts=docs/reliability/2026-12-18/scripts
ns=activity-review-1
cluster=${context#kind-}
python3 "$scripts/activity-manifests.py" "$share" "$ns" R 10
campaign_kubectl() {
  kubectl --kubeconfig "$config" --context "$context" --namespace "$ns" "$@"
}
campaign_kubectl create -f "$share/runs/$ns/cluster.json"
campaign_kubectl patch deployment idle-1 --type=merge \
  -p '{"spec":{"template":{"metadata":{"annotations":{"SlimFaas/TimeoutSecondBeforeSetReplicasMin":"5"}}}}}'
campaign_kubectl rollout status statefulset/slimfaas --timeout=150s
for fault in partition slow election
do
  python3 "$scripts/activity-partition.py" "$config" "$cluster" "$ns" "$fault" || exit 1
done
```

## Benchmark controls

The [controller](../../../.bin/run-activity-comparison.py) expects a fresh
process and a stable function count. For A, one barrier covers one key.
For B, C and D, it covers the full inventory. The controller retains each
split sample and retries at 25 ms intervals for up to five reads total.
It still requires positive progress and exact per-node interval deltas.
The [regression tests](../../../.bin/test-admission-benchmarks.py) verify
that a persistent one-pass discrepancy fails validation.

The [probe](activity-probe.patch) still targets `1a3aab26` in a disposable
export. It counts failed duplex exchanges and attempts to use POST during
backoff. Both advancing followers must export unchanged counters across idle
and load, with no stream reopen. The historical table cannot certify this
from stream counts alone.

In the fresh C and D checks the first scrapes already showed four and
five fallback attempts **per follower** respectively. These startup
attempts preceded the idle windows. No counter advanced for failures or
fallbacks during idle or load. The driver recorded 155 duplex pages for
155 peer requests with C and 157 for 157 with D. The first scrape can
miss earlier events, so the startup figures are lower bounds. One run
per variant validates the measurement path only.

## Native production comparison

The [individual runs](activity-review.csv) use the [same workload and metric
definitions](function-activity.md#workload-and-counters). Each run starts
three fresh persistent macOS ARM64 Native AOT gateways with 100 functions.
The warm worker has no pod admission. The short runs start 240 requests at
80/s, including 60 durable enqueues and 120 three-second streams. CPU per
request and the sampled sum of resident memory include drain. The additional
`outer_raft_http` field counts Raft HTTP requests including heartbeats
between the external scrapes enclosing the load and drain. The counters
exclude wire byte totals. A blank counter means no series was exported.
The production and experimental binaries are separate. The CSV uses the
driver's interpolated percentiles and independently checks the mixed
stream p99 against the individual first-body-byte samples.

Each row below averages two runs from a before, after, after, before
block. The TTFB column averages the two run-level stream p99 values.
The four candidate-to-control comparisons per block use the individual
runs, so comparison against a slow reference cannot hide a faster one.

| Block | Runtime | CPU ms/request | Peak MiB | Idle Raft HTTP | Load Raft HTTP | Raft entries | WAL bytes | Requests/s | TTFB p99 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 240 | Before | 10.619 | 373.38 | 56 | 599.0 | 197 | 301,795.5 | 40.128 | 6.74 |
| 240 | After | 11.095 | 376.86 | 58 | 602.0 | 200 | 303,627.0 | 40.132 | 6.28 |
| 240 repeat | Before | 11.234 | 368.41 | 58 | 608.0 | 200 | 302,724.0 | 40.139 | 6.76 |
| 240 repeat | After | 10.921 | 376.70 | 55 | 596.0 | 195.5 | 302,386.5 | 40.132 | 8.04 |
| 1,200 | Before | 7.658 | 424.94 | 58 | 2,152.0 | 903.5 | 1,413,603.0 | 66.747 | 5.69 |
| 1,200 | After | 8.124 | 402.48 | 57.5 | 2,161.0 | 903.5 | 1,410,810.0 | 66.748 | 5.89 |
| 1,200 repeat | Before | 7.717 | 417.82 | 59 | 2,152.0 | 900.5 | 1,413,882.0 | 66.746 | 5.47 |
| 1,200 repeat | After | 7.854 | 417.24 | 60.5 | 2,198.0 | 912.5 | 1,413,259.5 | 66.747 | 7.04 |

The first controls ranged from 4.88 to 8.60 ms. Each candidate fell
between them. During the repeat, both candidates exceeded both controls
by 12.8–25.6% on stream TTFB p99. The repeat is an adverse result.
Pooling the eight short runs would show only +6.1% and obscure it.
Each short run has just 120 streams. A separate block increased the
count to 1,200 requests and 600 streams per run, still starting 80/s.
The longer load window changes the share of startup and drain costs.
Compare within each block.

Percentage ranges below cover all four pairwise comparisons per block.
Positive values mean the corrected runtime measured higher.

| Requests | CPU | Peak MiB | Entries | WAL | Rate | Completion p99 | Stream TTFB p99 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 240 | +0.6 to +8.5 | -3.2 to +5.3 | -2.0 to +5.3 | +0.3 to +1.0 | within ±0.1 | -0.1 to +0.1 | -35.9 to +44.4 |
| 240 repeat | -6.8 to +1.3 | -2.9 to +7.7 | -6.3 to +2.1 | -0.5 to +0.3 | within ±0.1 | within ±0.1 | +12.8 to +25.6 |
| 1,200 | -4.7 to +17.9 | -10.2 to -0.1 | -2.3 to +2.4 | -0.6 to +0.2 | within ±0.1 | within ±0.1 | -8.9 to +17.5 |
| 1,200 repeat | -7.3 to +11.7 | -9.0 to +9.3 | -0.2 to +2.9 | -0.4 to +0.3 | within ±0.1 | within ±0.1 | +6.4 to +52.5 |

The 1,200-request block also gave different TTFB conclusions against
the two controls, so we repeated that block once. In `longrepeat/02-after`,
three streams started 11.30–11.32 seconds into the run and took 12.17,
12.26 and 27.37 ms to first byte. Request 901 started about 38 ms behind
its scheduled start. The driver and gateways share the host. This
observation cannot isolate the cause or rule out a runtime regression.

Across the four longer runs per binary, the mean run-level TTFB p99
rose from 5.58 to 6.47 ms (+15.9%). The repeat alone rose from 5.47 to
7.04 ms (+28.7%). CPU rose from 7.69 to 7.99 ms/request. Mean sampled
peak RSS fell from 421.38 to 409.86 MiB. Raft HTTP requests averaged
2,152 and 2,179.5, entries 902 and 908, WAL 1,413,743 and 1,412,035 bytes.
Completion p99 and rate were stable under pacing. The first-byte results
remain a concern despite small absolute differences.

Across all 18 runs, including C and D, 12,000 requests succeeded with
3,000 verified async receipts. All sampled gateways had zero local apply
lag at the scrape boundaries. Every idle window had 30 activity barriers
for 3,000 keys. No real scrape split was observed in this series. The
boundary regression is reproduced synthetically.

The warm comparison has no reductions and no observed peer check traffic.
It cannot measure the cost of the new GET during scale-down. In a separate
native check with one idle function and a five-second timeout, the counter
on the leader advanced from zero to two and then four over two complete
wake and return-to-zero cycles. Both wakes left the count unchanged. The
test of multiple simultaneous reductions verifies that they share a single
check per peer. The Strict admission failover test also retained the
seven-stream limit under nine attempts and delivered one queued HTTP 202
once. Advisory Local mode reached nine as expected.

The raw driver labels both production binaries `B-100`. A combined offline
export flagged duplicate repetitions. We preserved that export, then
grouped byte-identical result files by block and binary for the driver's
`report --campaign` command. The per-row observations and the comparisons
here are a focused screen. The full `compare --criteria non-regression`
profiles require separate sync and async reports and do not accept these
mixed-workload files. Formal non-regression remains **inconclusive**.

### Reproduce the comparison

Use the [Local build steps](function-activity.md#reproduce-local) with
.NET SDK 11.0.101. Export the production sources at `836f9975` and
`032b6ffd` separately. Publish both using the same options as the probe,
omitting the patch. Set `before` and `after` to those executables. Use
the worker and driver from `b6ec13f7` for all runs and the controller
from the same commit for the short runs. The
instrumented probe is built as in the original comparison using the patch
from `b6ec13f7`. Run serially in new output directories.

```bash
run_activity() {
  python3 .bin/run-activity-comparison.py --runtime "$1" --sequence "$2" \
    --worker "$out/worker/Fibonacci.dll" --functions 100 --output "$out/$3"
}
for block in matrix repeat
do
  run_activity "$before" B "$block-01-before"
  run_activity "$after" BB "$block-02-03-after"
  run_activity "$before" B "$block-04-before"
  if [ "$block" = matrix ]; then
    run_activity "$out/probe/native/SlimFaas" CD "$block-05-06-probe"
  fi
done
```

For the 1,200-request block, copy the controller at `ee03f625` into
a fresh source export. Change the single literal `"240"` following
`"--messages"` to `"1200"` and run the same before, after, after, before
sequence in a fresh root, repeating the block once. The recorded copy
resolved the repository root
from the working directory. We also revalidated all short-run scrapes
offline with `ee03f625`, which rejects a changed failure or fallback counter
even on a node that completed no new page.

The recorded runs used the controller's `execute` function with a separate
runtime path per row and one output root per block. The commands above
split roots per binary. Export each root with the driver's
`report --campaign` command. The CSV includes a digest per driver result.

| Input | SHA-256 |
| --- | --- |
| Native before | `d0a2c55c192a234d568ac6edc59eed9a1b4c38dc8aced7e2b2cbf9b7a34ca655` |
| Native after | `741ef4b4f122f8897af56c6a356f55506987043ae23872d1665ea5617d9f59ee` |
| Native probe | `4d4b464bcd479bfd8bc9d05b55cf2323fff78a2bd2d0185bffc173947e709ce1` |
| Worker | `c55485146d663d07c0433e73f037a768b1b19117acdd27783af42003c3a53179` |
| Driver | `a4fe95a163f9a1dcde8e67a71ccefc3be76aebe62ff8e21f293330ebd538872d` |
| Controller at measurement | `92f490ac8f2a086e2cc116da005e576a062ccacc46ff363d2e0f991c1cf45483` |
| Longer-run controller | `76441a8e400c7d619467ce3b558fa93d45eb6685db6c7e9deeab9a6d5392c4d8` |
| Experimental patch | `d9a6e7fe890bec3524ffc2524cdb9cfc1c34103cf502c047e62af3fe7aa05985` |
| Linux runtime before | `2267abdbf0ca5e6b64380e497925c983ff0f76722b3ff2944b564b212030e23f` |
| Linux runtime after | `7e476b25217e322f3579d99e2e81fb57fc1f78b0b0bafd759671ee1e61e0f3f5` |

## Trade-offs

A majority can make progress indefinitely with no evidence about a
particular follower's open sockets. Shortening a leader-side timeout
alone cannot fix that failure. The [live activity check](../../how-it-works.md#synchronizing-function-activity)
uses the existing private scaling HTTP client, peer discovery and
source-generated JSON. It adds one parallel GET per other serving gateway
per pass with proposed reductions. There is no polling for a warm pass
without reductions and no new coordination per request or SSE event.
The response lists active and recently completed calls pending checkpoint.
The existing Raft and durable enqueue paths stay unchanged.

A listed peer that cannot answer can defer unrelated reductions. Check
network policy and complete mixed-version rollouts. Removed peers leave
no permanent veto. Local simulation uses the captured activity inputs and
does not contact peers. A check cannot make a subsequent Kubernetes write
atomic with a new request. An in-flight scale request cannot be revoked.
