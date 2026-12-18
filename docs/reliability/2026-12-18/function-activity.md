# Function activity on three gateways

[Issue #611](https://github.com/SlimPlanet/SlimFaas/issues/611) asks how much
work can be removed from activity tracking while retaining the same wake and
queue guarantees. [PR #614](https://github.com/SlimPlanet/SlimFaas/pull/614)
already groups reads in `833be314`. The control below restores one read and
one awaited write per changed function on otherwise identical code. It isolates
the algorithm from the other changes in #614.

The [review follow-up](activity-review.md) combines the partition and SSE
tests, compares production B before and after the fixes, and checks for
duplex failures and POST fallbacks explicitly. The tables here retain the
original measurements and instrumentation at `836f9975`. The current probe
patch and controller include the additional checks.

## Decision

Keep B. The production binary has one consistent activity read per nonempty
pass. It keeps the normal checkpoint cadence and the existing admission
transport. C adds a connection and recurring updates from each follower even
when admission is disabled. D saves some writes but requires a fresh view of
every sender to make a safe decision during a partition. The short comparison
does not establish a general first-byte or throughput gain from either change.

| Variant | Activity reads | Extra peer traffic | Checkpoints |
| --- | --- | --- | --- |
| A | One barrier per function | None | Sequential changed values |
| B | One barrier per pass | None | Changed values through the existing batcher |
| C | B | Two duplex HTTP/2 streams | B |
| D | B | C | Followers with a recent reply can defer active refreshes until the stored value is two seconds old |

## Local results

These are arithmetic means of two runs per cell. Each p99 is computed within
one run before averaging. Barrier time, peer bytes and writes cover the load
and drain window. The [CSV](activity-runs.csv) also gives the idle window,
latency bounds, per-route timings, operation counts and individual results.

| Functions | Variant | Barriers | Barrier ms, total | Checkpoints | Peer bytes | Batch ops | Raft entries | WAL bytes | CPU ms/request | Peak MiB | Requests/s | Stream TTFB p99 ms |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | A | 87.5 | 36.49 | 36.5 | 0 | 225.5 | 205 | 303677 | 10.36 | 347 | 40.15 | 8.77 |
| 1 | B | 89.5 | 33.22 | 35 | 0 | 224 | 199 | 302880 | 9.53 | 359 | 40.14 | 5.06 |
| 1 | C | 90.5 | 32.46 | 36.5 | 51136 | 225.5 | 202 | 303389 | 9.95 | 358 | 40.13 | 7.96 |
| 1 | D | 90.5 | 36.46 | 15 | 52248 | 204 | 185 | 283980 | 10.36 | 357 | 40.14 | 10.12 |
| 100 | A | 8750 | 1409.28 | 37.5 | 0 | 226.5 | 194.5 | 304611 | 16.20 | 385 | 40.14 | 7.51 |
| 100 | B | 89.5 | 37.09 | 36 | 0 | 225 | 201 | 303282 | 10.01 | 376 | 40.13 | 5.77 |
| 100 | C | 89.5 | 31.41 | 35.5 | 53424 | 224.5 | 202.5 | 302880 | 10.78 | 391 | 40.14 | 6.59 |
| 100 | D | 89.5 | 33.01 | 15 | 51828 | 204 | 184.5 | 283586 | 10.28 | 376 | 40.13 | 7.56 |

With one function, all four variants used 30 barriers for 30 keys during
each idle window. With 100 functions, B used 30 barriers for 3,000 keys
in both windows. A used 2,800 and 3,000 respectively for the same number
of keys as barriers. The duration of each pass affects the number of cycles
in five seconds. Observed Raft HTTP requests went from 1,834 and 2,036 with
A to 60 and 58 with B. Each set of three complete gateway passes examined
300 keys and used three barriers with B.

At 100 functions, B used 38.2% less CPU per request on average than A.
Comparing each B run with **both** A runs gives a reduction of 36.8–39.6%.
Raft entries increased by 1.0–5.7%. D saved 6.5% of WAL bytes versus B
while adding about 52 KB of peer payload per run. CPU rose in each of the
four pairwise comparisons of C or D with either B at this function count.

All 3,840 requests succeeded, including 960 verified async completions.
Sampled apply lag was zero. In both Local blocks, each B versus each A
and each C or D versus each B stayed within the repository limits for
throughput, completion p99, CPU, peak RSS and entries per request. This
is a short screening result. Formal performance acceptance remains
**inconclusive** because the standard HTTP comparator does not consume
the mixed admission workload. The rate limit masks saturation throughput.

## Kubernetes results

The managed Linux ARM64 runs used a dedicated kind cluster with one gateway
on each of three nodes, normal probes, a single worker and an in-cluster
driver Job. Each row has a fresh namespace and persistent volumes. R is the
unpatched production binary. These are individual checks in the order shown.
The performance comparison is **inconclusive** with one run per cell and
no enclosing references. Keep these numbers separate from Native AOT.

| Functions | Variant | Keys | Barriers | Barrier ms, total | Checkpoints | Peer bytes | CPU ms/request | Peak MiB | Requests/s | Stream TTFB p99 ms |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | A | 880 | 880 | 193.98 | 37 | 0 | 27.56 | 815 | 40.15 | 21.04 |
| 10 | B | 880 | 88 | 48.89 | 35 | 0 | 24.97 | 823 | 40.16 | 20.98 |
| 10 | C | 890 | 89 | 40.78 | 37 | 58347 | 26.44 | 828 | 40.17 | 17.75 |
| 10 | D | 890 | 89 | 49.54 | 14 | 58036 | 25.97 | 826 | 40.15 | 19.21 |
| 10 | R | 890 | 89 | 64.90 | 36 | 0 | 26.37 | 822 | 40.15 | 21.16 |
| 100 | A | 8700 | 8700 | 1285.66 | 37 | 0 | 28.45 | 847 | 40.16 | 16.33 |
| 100 | B | 8900 | 89 | 55.78 | 37 | 0 | 25.04 | 846 | 40.16 | 18.01 |
| 100 | C | 8900 | 89 | 46.85 | 35 | 57268 | 25.33 | 847 | 40.16 | 18.96 |
| 100 | D | 9000 | 90 | 52.68 | 14 | 57894 | 25.94 | 849 | 40.14 | 17.45 |

With 100 functions the two idle windows for A and B recorded 2,045 and 57
Raft HTTP requests respectively. B consumed less CPU but had a higher stream
TTFB p99 here. Early startup retries before the first leader election are
retained in the logs. The first Kubernetes scrape starts metering some
instruments, so the first interval can start at zero. During load both
followers advanced duplex pages for C and D, with no new stream opened.
All 2,160 requests succeeded, including 540 verified async completions.
All three nodes reported consensus and zero local apply lag at each boundary.
No batch duplicates or sequence gaps were recorded in either environment.

## Recovery checks

- **Local Native AOT, production, pass.** The persistent three-node chaos
  run suspended a follower, the leader and then a quorum for two seconds
  each. Time to full recovery after resume was 0.39, 1.23 and 2.36 seconds
  respectively. Wake and cancellation and a full persistent restart passed.
  The complete run reported 113 accepted operations, none missing and ten
  with unknown client outcome. Unknown outcomes are excluded from confirmed
  delivery. The short pauses did not produce an observed change of leader.
- **Local admission failover, pass.** The separate election test maintained
  seven concurrent streams under Strict with nine competing requests.
  The queued request returned 202 and executed exactly once after recovery.
  Advisory Local admitted nine, as expected for independent gateway budgets.
  The admission unit suite exercises zero transitions, gaps, reordered
  observations, obsolete senders, snapshot repair and term changes.
- **Kubernetes production, pass.** After R, replace the last StatefulSet
  pod with #614 at `5e716289`, then roll it forward to `1a3aab26` on its
  existing volume. Verify new pod UIDs, three-member consensus, zero apply
  lag, HTTP and SSE through each gateway at both stages. Block TCP port 3262
  in one follower's network namespace. The follower stopped completing
  activity barriers while both remaining nodes served three-second streams.
  Removing the rules restored consensus, barrier progress and all three
  request paths. Finally, a request to a follower woke a zero-replica
  function with a five-second idle timeout. Replica count stayed positive
  throughout a twelve-second SSE response and returned to zero about
  6.2 seconds after completion.

The fault tests cover the retained runtime. C and D are experimental cost
measurements only. No fault-tolerance or release qualification is inferred
for their additional protocol.

## Experiment boundary

[The patch](activity-probe.patch) applies to an isolated build. The experiment
uses the existing admission reporter, private listener discovery, term, gateway
UID, sender incarnation, sequence, absolute values, zero transitions and
snapshot repair. One bounded page can be pending per follower. Frames have a
four-byte length prefix, a 256 KiB limit and at most 128 changes. An exchange
has a one-second deadline. A failure resets the reporter. Subsequent exchanges
use the existing POST path for two seconds before attempting another stream.
DotNext continues to use HTTP/1.1.

The leader can return changed capacity samples and a committed metric version.
The follower can skip redundant marker reads for up to 30 seconds. The
PromQL checkpoint stays in SlimData. The unannotated workload measures the
cost of activity synchronization and leaves the capacity and metric-version
paths idle. The experiment never sends request bodies, acknowledges queue
work, grants a permit or replaces the durable commit before HTTP 202.

The initial D pilot fell back to POST during cold election. Its 240 requests
and 60 queue receipts succeeded. It is excluded from the duplex comparison.
The measured build waits for consensus before the first exchange and shortens
the retry interval. The Local controller requires two followers with advancing
duplex page counts and no reconnect during either measurement window.
These original checks could miss a fallback just before the last scrape.
The [updated validator](activity-review.md#benchmark-controls) also checks
the new counters on both followers.

## Workload and counters

The [run table](activity-runs.csv) gives individual results and SHA-256 digests
of the driver JSON. Local uses macOS ARM64, .NET SDK 11.0.101, Release Native
AOT, one host and three persistent gateways with fresh state for each run.
The same managed Fibonacci worker, driver and payloads serve all variants.
One worker is warm. The other functions are idle at zero replicas. Each
Local function count runs in A B C D D C B A order. Each B is compared with both
enclosing A runs. C and D can also be compared with the enclosing B runs.

The idle interval spans five seconds between serial scrapes of the three
nodes. The driver schedules 240 starts at 80/s with up to 256 outstanding
requests, round-robin across gateways. Each group of four contains a short
HTTP GET, an SSE GET, a streaming chat POST and a durable enqueue. Both
streams hold for three seconds. Two queue slots serve 100 ms calls. The
driver verifies stream trailers, waits for drain and matches every queue ID,
request ID, payload length and SHA-256 to independent starts and completions.
Throughput includes HTTP 202 responses and the last stream's completion.
The rate cap and stream duration constrain throughput. This is a fixed-load
comparison.

- CPU includes the three gateway processes, consensus, monitoring and drain
  per successful client response. Peak RSS sums all gateways at each sample,
  taken about every 500 ms. The worker and driver are separate.
- The barrier histogram includes leader lookup, local application and the
  lease check. The sum is aggregate elapsed time across three processes.
  The mean divides that sum by successful barriers. The p99 is a histogram
  upper bound. The driver reports first-body-byte p99 across SSE and chat.
- Peer bytes count both directions of serialized observation payloads. They
  exclude frame prefixes, HTTP headers and transport overhead. Idle Raft HTTP
  requests include heartbeats and unrelated Raft calls.
- Operation and entry counts use the command batch metrics. WAL bytes sum
  applied entry bytes across replicas since the last snapshot. Snapshot
  thresholds are raised for these short runs. Local apply lag is sampled at
  the boundaries, so transient peaks can escape detection. Counters include
  the subsequent diagnostics refresh. Last batch latency and queue wait are
  point observations. CSV columns prefixed with `outer_` measure deltas
  between the external before/after scrapes and `end_max_` is the maximum
  across nodes at the final scrape. These scrapes enclose the driver's
  own narrower counter and resource windows.

## Reproduce Local

Run from the repository root with the pinned SDK and free loopback ports
30120–30123, 30131–30133, 3362–3364 and 6100–7100. Choose a fresh directory.
Only the exported tree receives the experiment.

```bash
set -eo pipefail
out="$PWD/artifacts/activity-replay"
mkdir "$out"
mkdir "$out/probe"
git archive 1a3aab26 Directory.Build.props Directory.Build.targets Directory.Packages.props \
  .editorconfig global.json eng src/SlimFaas src/SlimData | tar -xf - -C "$out/probe"
patch="$PWD/docs/reliability/2026-12-18/activity-probe.patch"
(
  cd "$out/probe"
  git init -q
  git apply "$patch"
  dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
    -p:SkipClientAppBuild=true -p:IlcGenerateDgmlFile=false -p:DebugType=none \
    -p:DebugSymbols=false -p:IlcGenerateDebugInfo=false -p:StripSymbols=true -o native
)
dotnet publish samples/Fibonacci/Fibonacci.csproj -c Release -o "$out/worker"
dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true
python3 .bin/run-activity-comparison.py --runtime "$out/probe/native/SlimFaas" \
  --worker "$out/worker/Fibonacci.dll" --functions 100 1 --output "$out/matrix"
driver=benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll
dotnet "$driver" report --campaign "$out/matrix" --output "$out/export.md"
```

Measured SHA-256 values follow.

| File | Digest |
| --- | --- |
| Native experiment | `0cd865fe33cafc9127f0e326340c499a49b162457623e4e59d040cdb083243bd` |
| Native production | `06dd16697bcbbb001c17aadc8954c06aef4af65a72d2c325f1c0d8f4e148fce9` |
| Managed driver | `a4fe95a163f9a1dcde8e67a71ccefc3be76aebe62ff8e21f293330ebd538872d` |
| Managed worker | `5fc94d44ad8be75db1230bc05ed8d66048d26b1f44e302a73e7166eb87c807a2` |

For the fault checks, publish the unmodified runtime with the same options
into `$out/native`, then run these commands serially.

```bash
python3 .bin/test-admission-local.py --runtime "$out/native/SlimFaas" \
  --worker "$out/worker/Fibonacci.dll" --output "$out/faults"
python3 .bin/test-slimdata-local-chaos.py --runtime "$out/native/SlimFaas" \
  --output "$out/recovery" --scenarios wake,chaos,restarts --durations 2 \
  --roles follower,leader,quorum --payload-sizes 65536 --traffic-interval 1 \
  --source-commit "$(git rev-parse 1a3aab26)"
```

## Reproduce Kubernetes

Use the exported experiment above and the same checkout for the other
binaries. Publish the managed assemblies to a fresh shared directory.

```bash
share="$out/share"
publish_linux() {
  dotnet publish "$1" -r linux-arm64 --self-contained false -c Release \
    -p:PublishTrimmed=false -p:PublishAot=false -p:UseAppHost=false \
    -p:SkipClientAppBuild=true -o "$share/$2"
}
publish_linux "$out/probe/src/SlimFaas/SlimFaas.csproj" probe
publish_linux src/SlimFaas/SlimFaas.csproj runtime
publish_linux benchmarks/SlimFaas.Benchmarks/SlimFaas.Benchmarks.csproj driver
publish_linux samples/Fibonacci/Fibonacci.csproj worker
```

Use a dedicated Linux ARM64 kind cluster with one control plane and two workers.
Mount `$share` at `/evidence` on all three nodes using `extraMounts`. The
shared path must support writing receipts and separate persistent volumes.
The measured node image was
`docker.io/kindest/node@sha256:6a3345f517a7df05185c648f83d18d464f2a94ea4a69eaee39b7e1de02611e59`.
Preload `mcr.microsoft.com/dotnet/aspnet:11.0.1` on all nodes.
To save disk, the recorded runs loaded the first four image layers as
`localhost/activity611:deps` and mounted a single copy of that image's
shared .NET runtime under `/evidence/usr/share/dotnet`. To render the exact
recorded paths, pass `--image localhost/activity611:deps` and
`--dotnet /evidence/usr/share/dotnet/dotnet` to the
[manifest generator](scripts/activity-manifests.py).

Set `config` to the dedicated cluster's kubeconfig and `context` to its
kind context. Repeat with a fresh namespace per row. The generator reuses
the repository's campaign resources and makes no Kubernetes API calls.

```bash
ns=activity-replay-1-b
variant=B
count=100
python3 docs/reliability/2026-12-18/scripts/activity-manifests.py "$share" "$ns" "$variant" "$count"
run="$share/runs/$ns"
campaign_kubectl() {
  kubectl --kubeconfig "${config:?}" --context "${context:?}" --namespace "$ns" "$@"
}
scrape_gateways() {
  for i in 0 1 2; do
    campaign_kubectl get --raw "/api/v1/namespaces/$ns/pods/slimfaas-$i:5000/proxy/metrics" \
      > "$run/$1-$((30121+i)).prom"
  done
}
campaign_kubectl create -f "$run/cluster.json"
campaign_kubectl rollout status deployment/fibonacci2 --timeout=90s
campaign_kubectl rollout status statefulset/slimfaas --timeout=150s
if [ "$count" = 100 ]; then sleep 25; else sleep 15; fi
scrape_gateways idle
sleep 5
scrape_gateways before
campaign_kubectl create -f "$run/job.json"
campaign_kubectl wait --for=condition=complete job/campaign-driver --timeout=360s
scrape_gateways after
campaign_kubectl logs job/campaign-driver > "$run/driver.log"
```

Check `Integrity`, `Failures`, `Samples`, `Resources` and `Counters` in
`$run/admission.json`. Save the three runtime logs and events. After checking
the namespace UID and `slimfaas-campaign` label, scale the campaign StatefulSet
and worker to zero and wait for their pods to exit before running the next row.
Retain the per-run evidence. Export with the same offline `report` command
using `$share/runs` as the campaign path.

| Measured managed assembly | SHA-256 |
| --- | --- |
| Experiment | `c68307fd7c1de025014e767296411c71a077e84971ca95274dfc59dc7d11ceba` |
| Production | `2e16721e785ca0393073eb8cc8b1c3b6290f7b6b58c216763b73d3e4fa7f8901` |
| Parent | `75fd18f8248b0a08238be4b684f56f5d07bd581eda537693b5f53e78dacaa005` |
| Driver | `e21aa38bd0626ca959596c33d49bc1dd223c1a73d5c8d9fa40b4f8623d1c990d` |
| Worker | `f9f67f03d06d3551315b6d95ff67d15b29ddc4dc849b76657327155862637695` |
