# HTTP admission on three Native AOT gateways, 17 December 2026

> **Historical result.** The [follow-up measurements](admission-streaming.md) supersede the recommendation below. The maintainer accepted the failed RSS threshold for this PR and tracks it in [issue 615](https://github.com/SlimPlanet/SlimFaas/issues/615). Strict now coalesces compatible operations internally. The separate StrictBatched preview mode was removed.

[Issue 610](https://github.com/SlimPlanet/SlimFaas/issues/610) · [PR 614](https://github.com/SlimPlanet/SlimFaas/pull/614) · [Per-run CSV](admission-results.csv) · [GC profile](admission-heap.csv) · [Previous measurements](../2026-12-16/admission-review.md)

**BLOCKED on peak memory under sustained mixed traffic with admission disabled.** The final cluster peaked at 489.8 and 491.3 MiB. The enclosing main runs peaked at 412.5 and 416.4 MiB. All four comparisons exceed the +10% limit. Plain HTTP met the raw limits. Two targeted changes restored asynchronous drain throughput and eliminated the observed 60-second strict client timeouts in the replay. Keep the public modes and prefer Strict for a shared cap.

## Final comparison with admission disabled

The annotation was absent. All measured requests succeeded in the completed default runs. Neither admission scrapes nor admission peer messages were observed. Ordinary Raft traffic and process metrics remain active.

Values below are arithmetic means of per-run values, including quantiles. The final candidate is `cac1961b` (CSV label `ordered`). Each pair uses its own enclosing main references. Throughput ends when clients finish. CPU, allocation and peak resident memory cover all three gateways through the asynchronous drain. The generator and worker are separate processes.

| Workload | Revision | Requests/s | p50 / p95 / p99 ms | First byte p99 ms | CPU ms/request | Allocated B/request | Peak MiB | Deliveries/s |
| --- | --- | ---: | --- | ---: | ---: | ---: | ---: | ---: |
| HTTP | main | 992.8 | 15.63 / 18.89 / 22.79 | 22.79 | 0.595 | 16,487 | 410.5 | — |
| HTTP | final | 992.6 | 15.72 / 18.99 / 22.40 | 22.40 | 0.598 | 16,851 | 425.0 | — |
| Mixed | main | 536.6 | 49.16 / 54.11 / 55.74 | 6.02 | 2.718 | 206,248 | 414.5 | 72.57 |
| Mixed | final | 537.4 | 50.68 / 54.10 / 55.85 | 6.31 | 2.543 | 146,325 | 490.5 | 72.73 |

First byte is the first body byte for plain HTTP and combines both streaming routes for mixed. The async 202 has no body. Its p99 header time was 17.98 ms on main and 17.88 ms on the candidate. One streaming first-byte pair exceeded +10% (6.78 vs 5.86 ms). The other three met it. The overall p95 and p99 passed in all four pairs.

| Mixed, per 48,000 requests | main | Final |
| --- | ---: | ---: |
| GC collections, gen 0 / 1 / 2 | 601.5 / 138.5 / 83 | 290.5 / 53.5 / 9 |
| Summed GC pause seconds | 1.131 | 0.673 |
| Logical operations / Raft entries | 30,184 / 21,735 | 33,573 / 21,852 |
| Raft-port TCP egress MB | 82.03 | 90.08 |
| Gateway TCP ingress / egress MB | 101.45 / 257.99 | 109.52 / 262.28 |
| End-of-drain RSS MiB | 394.6 | 427.6 |

We checked both candidate runs against both enclosing references in each block. We retained the [HTTP limits](../../benchmarking.md) of 90% throughput, +10% p95/p99, +20% CPU/request, +10% peak RSS, 2× Raft entries/request and zero errors. These are raw workload comparisons. The admission driver has no paired direct-worker normalization or pacing phase, so the results cannot certify the full platform profile.

### Peak memory and the cost of indexing

The sustained mixed runs reproduced the increase before and after the strict-waiter change. Mean RSS peaked at 499.2 vs 408.8 MiB in `long` and 490.5 vs 414.5 MiB (+18.4%) in `finalmix`. The latter saved 29.1% of allocated bytes and 6.5% CPU/request. Allocation rate and resident memory describe different costs.

An extra diagnostic pair (`heap`) sampled each node's GC counters every five seconds outside the scored runs. At about 93 s with 5,488 vs 5,470 queued items per replica, cluster RSS was 409.6 vs 482.8 MiB and committed GC memory was 153.9 vs 220.4 MiB. Last-collection heap size less reported fragmentation was 70.5 vs 95.0 MiB. The 66.5 MiB difference in committed memory accounts for much of the 73.2 MiB gap. Committed bytes and resident pages are different measures. The indexed queues use persistent trees and avoid the large array copies in main. These samples cannot attribute all retained bytes to an individual type. The peak recedes as the queue drains. There is no evidence here of an unbounded leak. Forcing collections, changing the GC budget or reverting the [indexed queue](../2026-12-16/admission-review.md) would require a separate evaluation of pause and drain costs.

## Why the asynchronous drain slowed down

On the incoming PR, mean worker service time was 107.4 ms against 106.7 ms on main. The ten-slot worker averaged only 6.76 requests in flight against 7.81. Its mean gap between a completion and reuse of capacity grew from 29.8 to 51.8 ms. Delivery fell from 73.17 to 62.92/s, even though client throughput was almost unchanged. A 202 measures acceptance, so it misses this slowdown.

The queue worker was repeatedly draining completions that arrived while it awaited the previous durable commit. That postponed dispatch into the slots already freed. We changed only the size of the drain pass. The worker takes the prefix present on entry and returns to dispatch. Later completions already signal the next cycle. An empty pass also avoids allocating the settlement collections. SlimData still commits each attempt. The gateway still owns transport and never coordinates per stream event.

The paired replay restored the gap to 30.1 ms against 29.7 ms and occupancy to 7.79 against 7.81. The test `Queue_drain_yields_to_dispatch_when_more_responses_arrive_during_persistence` holds the first commit open, completes a third response and verifies the two settlement passes. Each timing estimate uses the independent worker journal. Occupancy is cumulative service time divided by the first-start to last-completion interval. Refill pairs ordered completion i with ordered start i + 10 while work remains. It estimates slot reuse across the pool.

### Earlier comparisons and the submission tail

* The initial 200,000-request HTTP runs averaged 928.2 vs 963.7/s, with p99 23.91 vs 23.85 ms. Those runs and both shorter repeats met the raw limits. The final difference was 364 extra bytes allocated per request.
* In the 12,000-request mixed blocks, peak RSS exceeded the limit in 6/8 comparisons before the drain change and 2/8 after it. Afterward, 4/8 async p99 and 5/8 streaming first-byte p99 comparisons exceeded +10%. In each block one candidate run beat both references on async p99 and the other lost to both. The longer runs above made the memory cost reproducible.
* Async p99 in those two short replays ranged from 15.8–22.5 ms on main and 15.6–25.5 ms on the drain fix. A 77.9 ms submission overlapped 67.3 ms on another gateway and a 28.0 ms client start gap. Main showed 75.2, 67.3 and 22.0 ms. This points to a shared stall. A closed-loop start gap alone cannot distinguish client scheduling, disk or consensus latency. The previous 739 ms tail came from a different managed backlog workload. It did not repeat here. No consistent submission slowdown was found in the longer Native AOT tests.

## Local and metric freshness

Two adaptive runs enclosed two fixed runs with the same final candidate, load and worker. Age is measured at dispatch. The table shows both observed histogram bounds for p99 in milliseconds. Age p95 was bounded by 327.68 ms and wait p95 by 655.36 ms throughout.

| Interval | Requests/s | Scrape bytes | Mean age | Age p99 bounds | Wait p99 bounds | Stream first byte p99 | CPU ms/request | Peak MiB | Raft entries | Peer sends |
| --- | ---: | ---: | ---: | --- | --- | ---: | ---: | ---: | ---: | ---: |
| Adaptive | 178.5 | 6,700,729 | 195.6 | 5243, 655 | 655, 655 | 403.8 | 3.238 | 369.2 | 2041 | 434.5 |
| 250 ms | 204.4 | 7,383,390 | 157.1 | 328, 655 | 5243, 655 | 403.2 | 3.014 | 388.1 | 1890 | 445 |

Adaptive scraping saved 9.2% of scrape bytes at the cost of older samples. The adaptive runs ranged from 157 to 200 requests/s, the fixed runs from 166 to 243. These overlap too much to attribute a speed difference. The preceding `local2` series saved 18.8% with a mean age of 206 vs 155 ms. All eight replays passed. The incoming `local1` series stopped on the third run. A sync GET returned 503 when the gateway invalidated its target before dispatch. The run failed even though all 1,000 async receipts matched. The test kept the final eligibility check and the original failure threshold.

## Strict versus StrictBatched

Each cell lists Strict first, then StrictBatched. Each number averages two runs. Balanced sends a third to each node, skewed sends 80% to the first and 10% to each other gateway while preserving the same route mix. Both modes use a dynamic cap of seven. At 256 clients, p99 approached the duration of the first 2,000-request runs. We increased these to 8,000 requests with 1,600 warm-up messages to observe sustained contention. The other cells used 2,000 requests after 400 warm-ups. Each 256-client run lasted about 80–86 s.

| Clients | Traffic | Requests/s | p99 seconds | CPU ms/request | Allocated KiB/request | Raft entries |
| ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 16 | Balanced | 99.4 / 99.0 | 0.91 / 0.95 | 7.05 / 6.91 | 425.9 / 396.2 | 2200.0 / 2166.5 |
| 16 | Skewed | 98.1 / 99.0 | 0.98 / 0.87 | 6.15 / 6.12 | 378.5 / 359.5 | 2052.0 / 2071.5 |
| 64 | Balanced | 97.4 / 97.7 | 2.66 / 2.67 | 6.62 / 6.69 | 432.5 / 407.3 | 2143.0 / 2188.0 |
| 64 | Skewed | 93.3 / 95.8 | 1.46 / 1.41 | 6.26 / 6.26 | 393.1 / 361.7 | 2020.5 / 1984.0 |
| 128 | Balanced | 97.8 / 94.8 | 4.95 / 4.78 | 6.70 / 6.53 | 424.7 / 395.6 | 2102.5 / 2113.5 |
| 128 | Skewed | 93.2 / 95.9 | 2.97 / 2.98 | 6.38 / 6.42 | 404.3 / 401.3 | 1984.5 / 2029.0 |
| 256 | Balanced | 96.4 / 95.1 | 8.70 / 10.52 | 6.52 / 6.61 | 468.0 / 447.0 | 8621.0 / 8760.0 |
| 256 | Skewed | 96.6 / 96.6 | 4.96 / 4.98 | 6.52 / 6.52 | 487.0 / 459.3 | 8216.0 / 8184.0 |

Across the eight cells, weighted equally, StrictBatched changed throughput by +0.22%, CPU/request by −0.26%, peak RSS by −0.20%, Raft entries/request by +0.46% and measured Raft-port bytes/request by +1.61%. Throughput differences ranged from −3.08% to +2.99%. The p99 change ranged from −10.65% to +20.88%. The only consistent improvement was allocation, lower in every cell and down 5.45% overall (436,992 to 413,161 B/request). All 112,000 requests succeeded and all 28,000 durable IDs reconciled. The same cap and fault checks passed for both modes. Two repetitions per mode give limited precision. Seven slots and a real worker can mask the larger state-machine savings seen in the [isolated replay](../2026-12-16/admission-review.md).

Prefer Strict as the operational default when a shared cap is required. Keep StrictBatched available. If simplifying it in future, separate coalescing of committed mutations from retaining idle grants. Roughly 30 lines of runtime logic are specific to grant reuse, preallocation, return and reclamation in `SlimData/HttpAdmission.cs` (252–257, 344–348, 434–447, 449–451), its broadcast call and the idle check in `AdmissionWorker.cs`. This is a scope estimate before compatibility handling. Removing those branches indiscriminately would change persisted-state behavior. The shared attempt, proof, recovery and settlement logic stays. Both modes require a committed validation on every use. The measurements give no basis for local spending of grants or a second distributed protocol.

### Effect of local waiter ordering

In the first 8,000-request sweep at 256 clients, balanced Strict timed out twice and StrictBatched three times. All five clients reached the existing 60 s deadline before headers. Every accepted durable ID still reconciled. The 120 s server admission limit and the 60 s client limit were unchanged in the replay. The skewed runs had zero errors.

Every waiter could compete on every local wake-up. New arrivals repeatedly overtook older requests. The gateway now retains the order of waiting requests in the existing function load object. Only the oldest group, bounded by the static function parallelism, competes for strict claims under contention. Registration and cancellation use constant-time list operations. The list is allocated only on first wait. SlimData still validates each claim. This gives local priority without promising a global FIFO order.

The replay completed all 64,000 requests with 16,000 matched deliveries. At balanced load the mean p99 fell from 27.60 to 8.70 s in Strict and from 31.39 to 10.52 s in StrictBatched. Throughput fell from 97.5 to 96.4 and 98.0 to 95.1 requests/s respectively. Allocations fell from 596 to 479 and 571 to 458 kB/request. At skewed load p99 fell from 18.83 to 4.96 s and 17.38 to 4.98 s. The previous failure counts remain in the CSV.

## Issue 610 checks

* The complete .NET test run passed 2,958 tests. The clock-driven [admission tests](../../../tests/SlimFaas.Tests/AdmissionTests.cs) and [gateway tests](../../../tests/SlimFaas.Tests/HttpAdmissionGatewayTests.cs) cover pressure and recovery, per-path sample lifetime, stale and out-of-order results, target changes, cold discovery, cancellation, dispatch and waiting limits. Nine Python helper tests passed.
* [SlimData tests](../../../tests/SlimData.Tests/HttpAdmissionTests.cs) cover both strict modes, the seven-of-ten budget, rule selection with both async flag values, no attempt spent while blocked, exactly one dequeue after a release when allowed, duplicate releases, capacity drops, idle grants and delayed or stale proofs. These are deterministic state-machine checks.
* [Native local smoke](../../../.bin/test-admission-local.py) on the final macOS binary covered the cold h2c streaming POST, generic SSE, 401/429, timeouts and truncation. Local admitted nine concurrent streams against seven slots. Both strict modes held seven through leader suspension and election, returned two 503s, kept the durable request queued and delivered it once. A separate Linux network namespace ran the same revision as managed Release with total Raft packet loss. Both strict modes rejected with 503 and recovered SSE and one HTTP 200 after restoration.
* [Linux and Windows recovery](https://github.com/SlimPlanet/SlimFaas/actions/runs/50068194528) and [main CI](https://github.com/SlimPlanet/SlimFaas/actions/runs/50068194773) exercised the final runtime. The [Kubernetes smoke](../../../.bin/test-kubernetes-streams.sh) covers StrictBatched, SSE, HTTP/2 worker traffic and replacement. The full pressure matrix ran in native local mode. The [Guided Tour](../../guided-tour.md#share-seven-worker-slots) uses the existing demo manifest.
* An earlier Ubuntu disk-full recovery attempt on `d3702b80` left one follower without a leader at the readiness deadline and passed on retry. The Windows coverage job on `cac1961b` observed a leadership change in `RaftClusterTests.MessageExchange` at forced replication. The same test passed in the full local suite and the identical Windows job passed on retry. The first long control and the failed load runs are retained in the local archive. No deadline or threshold was relaxed.

## How to reproduce

The host was an Apple M4 Pro with 14 cores and 48 GB RAM, macOS ARM64, .NET SDK 11.0.101. Each run started three fresh persistent Native AOT Release nodes on loopback. The load generator and one Release Fibonacci worker were identical throughout. New modes have no equivalent on main. Their comparisons use the same candidate on both sides.

| CSV variant | Gateway source | Native executable SHA-256 |
| --- | --- | --- |
| 92421fde | main at 92421fde9daf07b0a9b086141363f67cba2b5403 | `b7df21d0af15a71a6aa05bed5522230b6274eb8ce50fc4da108315de8e247620` |
| 9a67256b | incoming PR at 9a67256bd457facd04c82d127b8f6dc711032cc1 | `a14d053e05d3be472b2d7eed1eadff29cef2c3b435829bb5171e5d66e3946451` |
| trial1 | incoming PR plus the bounded drain in d3702b8086df5fe8e09e09a2e4b252ee28b62e63 | `3263c4cf504b0427dd01f5f31bce538e67c6adcffe4f16ddd4a10ac29b6ee70c` |
| ordered | final runtime cac1961b85b5fa8dd7cd93ac6d19485e8602170a | `826fe2ec21662d0e14de74c906028a8cbe87078cc2a8416517d9893ef2f781df` |

The drain trial preceded its explanatory comments. The final gateway was built from the same runtime sources as the committed revision. The driver stayed frozen at the version built for the original comparison, including through the internal waiter API adjustment to the separate peer probe. Driver SHA-256 was `f2897e5d336845f577bd3b4904fd5c4d7dddcec5464c0e7520ad3cedf25fee44` and worker SHA-256 was `dc3fc42cd73787a12f7fe15365086b1c06c6a14fc54f10212ea3b001a701f625`.

Publish each gateway from a separate checkout with the same options. Build the [admission driver](../../benchmarking.md#per-pod-admission) from `ab296b72` once. Use the same published Fibonacci worker for every run.

```bash
dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
  -p:PublishAot=true -p:IlcGenerateDgmlFile=false -p:SkipClientAppBuild=true \
  -p:DebugType=none -p:DebugSymbols=false -p:IlcGenerateDebugInfo=false \
  -p:StripSymbols=true -o native
```

Use the local demo's `fibonacci2` worker alone with `AdmissionTour=true`, `Fibonacci__ReceiptDirectory` pointing to an empty run-specific folder, and minimum idle replicas 1. Set the static function and pod caps to 10. Keep the existing Prometheus path and port. Omit `SlimFaas/Admission` for Default. For other modes keep the demo Shared rules (depth 7/1 and simulated KV cache 80/30), dynamic maximum 7, adaptive intervals 5000/1000/250 ms, `Async.UseMetrics=false`, Sync wait 120 s and set `MaxPendingPerGateway=512` for the concurrency sweep. Only the fixed control sets all intervals to 250 ms.

Use entry port 30120, gateway ports 30121–30123 and Raft ports 3362–3364. Wait for readiness and GET `/function/fibonacci2/hello/admission` through each gateway. Then run the Release driver directly against all three ports. Example for the short mixed block with the drain trial and no admission annotation, with `run` set to the current output directory.

```bash
driver=benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll
dotnet "$driver" admission --node-urls http://127.0.0.1:30121,http://127.0.0.1:30122,http://127.0.0.1:30123 \
  --mode Default --build trial1 --scenario mixed --distribution balanced --concurrency 16 \
  --warmup-messages 1600 --messages 12000 --output "$run" --receipts "$run/receipts"
```

Warm-up uses the same clients, routes and distribution. The queue drains before measurement. Mixed assigns equal shares to GET hello, generic SSE and streaming chat POST with 50 ms delay, and durable POST compute. The HTTP-only scenario is `warm` without `--receipts`. All runs used HTTP/1.1 at the client. The number in each label gives the order within a block. All complete comparisons use A, B, B, A.

| Label | A / B | Warm / measured per run | Clients |
| --- | --- | ---: | ---: |
| http1 | main / incoming | 30,000 / 200,000 | 16 |
| http2 | main / drain fix | 6,000 / 40,000 | 16 |
| mix1, mix2 | main / incoming | 1,600 / 12,000 | 16 |
| exp, exp2 | main / drain fix | 1,600 / 12,000 | 16 |
| long | main / drain fix | 4,800 / 48,000 | 16 |
| local1, local2 | adaptive / fixed on incoming, then drain fix | 800 / 4,000 | 16 |
| ch… | Strict / StrictBatched on drain fix | 400 / 2,000 | 16, 64, 128, 256 |
| pressure256… | Strict / StrictBatched on drain fix | 1,600 / 8,000 | 256 |
| heap | main then drain fix, diagnostic pair only | 4,800 / 48,000 | 16 |
| finalwarm | main / final | 6,000 / 40,000 | 16 |
| finalmix | main / final | 4,800 / 48,000 | 16 |
| finalLocal | adaptive / fixed on final | 800 / 4,000 | 16 |
| final16…, final64…, final128… | Strict / StrictBatched on final | 400 / 2,000 | 16, 64, 128 |
| ordered256… | Strict / StrictBatched on final | 1,600 / 8,000 | 256 |

The CSV covers 122 completed driver runs, including six client failures in four earlier runs. All 304,000 measured requests on the final candidate passed, including 56,000 accepted async requests. The pilot (Strict on the incoming PR) is excluded from comparisons. The first long reference, `hold-01`, lost resource collection to a 60 s HTTP timeout. There was no final driver result. The worker journal recorded 13,014 completions including warm-up against 13,200 planned. Accepted IDs cannot be reconstructed from that partial run. It remains inconclusive and separate from the fresh `long` block.

## Reading the CSV

* Times are in ms except `seconds`, `cpuWindow` and `drainSeconds`. The latter spans first worker start to last completion. Quantiles are interpolated from the recorded client samples. The failed run includes its failed client sample in the offline quantiles. `headers` includes the empty 202 responses. `postHeaders99` measures acceptance headers. `body` measures first body bytes and `stream` combines the two streaming routes. `postGap` is the maximum interval between client starts during the slowest submission. `overlap` columns give the longest overlapping requests on other gateways.
* `rss` is peak simultaneous cluster working set in MiB, sampled approximately every 500 ms. GC memory deltas are in MiB. `alloc` is the allocation counter delta per offered request in bytes. CPU uses successful requests. GC collections are per run. Counters include the final diagnostics refresh, so short runs include some background work. `ops` and `raft` count logical batch operations and Raft batch entries respectively.
* `netIn` and `netOut` are cluster TCP bytes from one-second macOS nettop samples on the three owned PIDs. `raftOut` sums positive per-connection egress deltas for the Raft ports near the CPU window. This estimates replication traffic including responses, forwarding and heartbeats. Short connections can be missed. Exact replicated log payload bytes are unavailable because the WAL size gauge resets on snapshots. `peer` and `peerBytes` use the independent admission HTTP counters. `scrape` counts response bytes. Age and wait use the runtime histogram buckets. Blank cells indicate an absent observation. `resultSha256` hashes the original uncompressed driver JSON. The GC profile gives MiB, seconds, summed collections and average queue depth across replicas. Its per-node views refresh asynchronously.
* For every completed mixed run the worker journal was independently checked for exactly one start and completion per accepted client ID, the matching queue ID, function, 26-byte length and SHA-256 `7cf8d6349aad72ec474f8b0818a19a602f79e1b9f51baddbc46944e655d6170c`. Warm-up IDs are separate. Missing, unexpected, duplicate and corrupt receipts were checked independently of queue depth. This verifies these runs only. It does not imply exactly-once semantics across faults.
