# Streaming latency and simplified Strict admission, 17 December 2026

[Issue 610](https://github.com/SlimPlanet/SlimFaas/issues/610) · [PR 614](https://github.com/SlimPlanet/SlimFaas/pull/614) · [Run measurements](admission-streaming-runs.csv) · [Route distributions](admission-streaming-routes.csv)

**No repeatable first-byte p99 regression with admission disabled.** The final binary passed all four comparisons for isolated SSE GET, streaming chat POST and the two stream types combined in mixed traffic. We left the proxy unchanged. Strict now batches compatible operations without holding spare capacity. Under contention, limiting competing claims reduced logical operations and network traffic. Latency still varies between gateways.

**Peak RSS still fails.** Mixed traffic on three gateways peaked at 499.8 and 507.0 MiB against 412.7 and 424.8 MiB on main. The mean increased 20.2% (503.4 vs 418.7 MiB), over the +10% limit in all four comparisons. The [previous profile](admission-final.md#peak-memory-and-the-cost-of-indexing) measured 490.5 vs 414.5 MiB (+18.4%). The maintainer deferred memory retention and index lifecycle work to [issue 615](https://github.com/SlimPlanet/SlimFaas/issues/615). No memory threshold or GC setting changed.

## Final comparison

Each cell gives the **reference / final** arithmetic means of per-run values, including quantiles. The final runtime is `3d2fc630`. The reference is main `92421fde` without admission or the previous Strict implementation `fca5ade1` for Strict rows. Each block runs reference, final, final, reference with fresh state. We compare each candidate with both enclosing references. Four comparisons share four runs and are not independent trials.

| Workload | Client requests/s | p50 ms | p95 ms | p99 ms | CPU ms/request | Allocated B/request | Peak MiB | Raft entries |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| HTTP | 9,485.3 / 9,374.8 | 1.63 / 1.65 | 2.23 / 2.23 | 3.34 / 3.30 | 0.473 / 0.479 | 14,741 / 15,169 | 444.0 / 450.0 | 223.0 / 257.0 |
| SSE GET | 294.5 / 294.5 | 54.35 / 54.36 | 55.87 / 55.92 | 57.86 / 58.29 | 1.078 / 1.079 | 22,274 / 22,613 | 419.1 / 413.9 | 358.5 / 366.0 |
| Chat POST | 295.3 / 295.2 | 54.15 / 54.18 | 56.14 / 56.09 | 58.71 / 58.59 | 1.217 / 1.219 | 24,958 / 25,219 | 413.9 / 409.3 | 338.5 / 339.0 |
| Mixed | 562.9 / 564.4 | 47.31 / 40.15 | 52.56 / 52.57 | 53.41 / 53.40 | 3.076 / 2.881 | 210,417 / 140,889 | 418.7 / 503.4 | 21,047.0 / 21,030.0 |
| Strict 16 | 97.4 / 96.8 | 79.80 / 71.07 | 618.31 / 678.13 | 933.44 / 997.10 | 7.127 / 7.261 | 430,221 / 405,178 | 370.5 / 366.1 | 4,281.0 / 4,406.0 |
| Strict 256 balanced | 96.0 / 94.9 | 1,530.80 / 1,467.39 | 7,330.38 / 7,845.10 | 8,587.39 / 8,345.02 | 7.239 / 7.556 | 452,501 / 433,977 | 443.8 / 437.7 | 8,256.8 / 8,742.8 |
| Strict 256 skewed | 95.2 / 96.1 | 4,227.90 / 4,254.52 | 4,693.85 / 4,532.62 | 5,374.61 / 5,277.23 | 7.259 / 7.503 | 479,646 / 465,750 | 412.2 / 407.1 | 7,933.5 / 8,404.2 |

The 40 final comparison runs completed 2,096,000 measured requests with zero client errors. Independent worker journals matched all 88,000 accepted async requests, including 44,000 on the candidate. Each request ID had one start and one completion with the returned queue ID, 26 bytes and matching SHA-256. We checked warm-up receipts separately. On unannotated mixed traffic, 202 header p99 was 16.13 / 15.54 ms, worker service averaged 113.89 / 113.45 ms and deliveries ran at 71.51 / 72.04 per second. Raft-port egress was 80.8 / 88.6 MB per run. Both sides recorded zero admission waits, admission peer messages and scrape bytes.

### First body byte

Headers end at `ResponseHeadersRead`. First byte ends at the first positive body read. Lag is the difference **within each request**. The worker histogram measures mean execution including warm-up and the 50 ms delay between a flushed first event and the stream trailer. It cannot time the upstream first flush separately. A bodyless 202 contributes only to header and completion statistics.

| Route | Headers p99 ms | Body p50 ms | Body p95 ms | Body p99 ms | Body p99 range by run | Δ p99 | Above +10% | Lag p99 µs | Worker mean ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| SSE GET | 6.73 / 6.79 | 3.74 / 3.75 | 5.56 / 5.54 | 6.73 / 6.80 | 6.47–6.99 / 6.58–7.01 | +1.01% | 0/4 | 2.4 / 2.6 | 51.255 / 51.269 |
| Chat POST | 8.36 / 8.03 | 3.90 / 3.90 | 6.45 / 6.54 | 8.36 / 8.03 | 8.18–8.54 / 7.99–8.07 | -3.93% | 0/4 | 2.6 / 2.4 | 50.979 / 50.975 |
| HTTP | 3.32 / 3.27 | 1.63 / 1.64 | 2.22 / 2.21 | 3.33 / 3.28 | 3.19–3.46 / 3.26–3.29 | -1.50% | 0/4 | 4.5 / 4.9 | 0.005 / 0.005 |
| Mixed HTTP | 2.99 / 2.93 | 0.64 / 0.64 | 1.02 / 1.02 | 2.99 / 2.93 | 2.74–3.24 / 2.84–3.02 | -1.91% | 1/4 | 3.3 / 3.2 | 0.009 / 0.009 |
| Mixed SSE | 2.52 / 2.39 | 0.54 / 0.54 | 0.94 / 0.94 | 2.52 / 2.39 | 2.41–2.62 / 2.36–2.42 | -5.04% | 0/4 | 2.5 / 2.3 | 50.790 / 50.788 |
| Mixed chat | 2.79 / 2.99 | 0.65 / 0.66 | 1.05 / 1.03 | 2.79 / 2.99 | 2.74–2.85 / 2.92–3.05 | +6.89% | 1/4 | 2.5 / 2.6 | 50.644 / 50.648 |
| Mixed streams | 2.67 / 2.66 | 0.60 / 0.60 | 0.99 / 0.99 | 2.67 / 2.66 | 2.55–2.79 / 2.58–2.74 | -0.39% | 0/4 | 2.5 / 2.4 | — |

* The final isolated first-byte p99s, in execution order, were 6.99, 6.58, 7.01, 6.47 ms for GET and 8.18, 8.07, 7.99, 8.54 ms for chat. Combined mixed streams took 2.79, 2.74, 2.58, 2.55 ms. Mixed chat alone had one crossing (3.05 vs 2.74 ms), as did mixed ordinary HTTP. The routes have different numbers of concurrent streams. Compare within each workload.
* Before the Strict-only waiter fix, two complete blocks per route on `a1f0c8b1` had 0/8 crossings for isolated GET (6.31 / 6.42 ms) and 0/8 for isolated chat (7.59 / 7.25 ms). Mixed streams had 1/8 (2.38 / 2.20 ms). That comparison paired 2.78 ms with 1.90 ms. The same candidate beat the opening reference of 2.84 ms. The host switched from battery to AC during that block with the same power mode. These runs and the [earlier 6.78 vs 5.86 ms observation](admission-final.md#final-comparison-with-admission-disabled) remain separate from the final results.
* Direct worker controls before and after the first series had GET first-byte p99s of 4.35 and 6.69 ms and chat p99s of 4.33 and 6.40 ms. Their medians were 1.17–1.19 and 1.55–1.58 ms respectively. The final gateway medians were about 2.6 and 2.3 ms higher. This includes scheduling, the extra HTTP hop and queueing. Separate runs cannot isolate pure proxy CPU time. The microsecond lag after headers gives no evidence of extra body buffering.

### Raw limits

Counts show comparisons **outside** the existing limits. These are unpaced admission-driver measurements. The platform comparator requires paired direct-worker measurements in a different format, so these results cannot certify the full normalized platform profile. The criteria require at least 90% of reference throughput and zero errors. They allow up to +10% for p95/p99 and first-byte p99, +20% CPU/request, +10% peak RSS and 2× Raft entries/request. The raw mixed RSS check fails. The Strict latency and skewed throughput checks are inconclusive across repetitions.

| Block | Rate | p95 | p99 | First byte p99 | CPU | Peak RSS | Raft |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| HTTP | 0/4 | 0/4 | 0/4 | 0/4 | 0/4 | 0/4 | 0/4 |
| SSE GET | 0/4 | 0/4 | 0/4 | 0/4 | 0/4 | 0/4 | 0/4 |
| Chat POST | 0/4 | 0/4 | 0/4 | 0/4 | 0/4 | 0/4 | 0/4 |
| Mixed | 0/4 | 0/4 | 0/4 | 0/4 | 0/4 | 4/4 | 0/4 |
| Strict 16 | 0/8 | 4/8 | 4/8 | 2/8 | 0/8 | 0/8 | 0/8 |
| Strict 256 balanced | 0/8 | 2/8 | 2/8 | 2/8 | 0/8 | 0/8 | 0/8 |
| Strict 256 skewed | 1/8 | 2/8 | 0/8 | 0/8 | 0/8 | 0/8 | 0/8 |

### What the Strict replay changed

With coalescing alone, balanced load at 256 clients increased mean p95 from 8.22 to 9.56 s (+16.45%, 6/8 crossings). Every request over nine seconds in each affected leg came through a single gateway. Which gateway was slow varied. One wake-up could prompt the entire eligible local window to propose claims for one free slot. We now bound concurrent waiter proposals by the observed free slots across the function and eligible pods using the existing local in-flight count. SlimData still rechecks every claim at commit. A rejected or cancelled claim releases its local count.

| Mixed Strict | Logical operations | Raft-port MB | Mean recorded wait ms | Mean metric age ms | Stream first byte p99 ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| 16 balanced | 14,918 / 11,291 | 27.21 / 23.54 | 217 / 245 | 150 / 149 | 936 / 993 |
| 256 balanced | 30,608 / 21,946 | 54.11 / 45.62 | 3,788 / 4,177 | 143 / 144 | 8,715 / 8,348 |
| 256 skewed | 28,943 / 21,368 | 51.44 / 43.67 | 3,638 / 3,687 | 144 / 139 | 5,551 / 5,434 |

* At 256 balanced, logical operations fell 28.3% and Raft-port bytes 15.7%. CPU/request grew 4.4% and Raft entries 5.9%. Smaller batches can still mean more entries. Mean p95 increased 7.0% and mean p99 fell 2.8%. One candidate leg reached 10.52 s p95 and 10.80 s p99, exceeding both references. The other three had p95s of 6.51–7.37 s. No synchronous request on the final binary took longer than 11.08 s. This bounds observed waits only. Gateways do not enforce a global FIFO.
* At 256 skewed, one candidate ran at 89.19 requests/s against 99.05 and 99.28. The repeat ran at 98.21 and 98.51 against 92.18 and 90.23. The throughput miss did not repeat. At 16, all four candidate p95s were slower (661–703 vs 601–633 ms). Mean p95 rose 9.67%, p99 rose 6.82% and throughput fell 0.59%. Half the p95 and p99 comparisons failed the raw limit. This is a real cost at lower contention.
* Wait metrics cover requests that queued locally. Histogram upper bounds for p95 and p99 appear per run in the CSV. At 256 balanced the p99 bound was 10.49 s except for one final run in the 20.97 s bucket. Histogram bounds are coarse and cannot be subtracted from client quantiles.

## What changed in Strict

The [earlier eight comparisons](admission-final.md#strict-versus-strictbatched) gave the fourth mode a 0.22% throughput gain and 5.45% lower allocation, with 0.46% more Raft entries and 1.61% more Raft-port bytes per request. We kept coalescing and removed idle capacity.

* SlimData applies consecutive compatible operations on the same queue in order. Each claim, release or uncertain outcome has its own validation and result. A rejected operation cannot consume a slot. The group shares one budget update.
* Only actual reservations remain charged. We removed speculative allocation, idle reuse, return, reclamation, periodic checks and the preview format conversion. The [combined change](https://github.com/SlimPlanet/SlimFaas/compare/fca5ade1...3d2fc630) added 37 lines and removed 93 across six production files. Gateways still own HTTP and SlimData still owns durable transitions. No per-event coordination or new background work was added.
* The public modes are `Default`, `Local` and `Strict`. The unmerged `StrictBatched` name and numeric value 3 are invalid. Use `Strict`. The preview admission records changed format. Do not mix preview nodes with this build or replay preview admission logs and snapshots into it. The snapshot test restores current active and uncertain reservations even after a limit reduction.

## Validation

All 2,954 .NET tests passed, including the admission, callback, snapshot and recovery cases. The documentation site passed 14 tests and the static export checked 24 pages.

The [native smoke](../../../.bin/test-admission-local.py) observed nine concurrent streams for Local and seven for Strict across a leader change. It also checks cold HTTP/2 streaming, exact generic events, 401/429, truncation and the queued request starting after a slot opens. An isolated Linux Raft partition returned 503 and recovered to a working stream and one HTTP delivery. The build used the macOS command line tools. The existing MemoryPack trim and Native AOT warnings remained. The earlier drain replay checked 10,000 acquisition/release pairs and 1,000 deferred/DLQ operations. See [runtime CI including Kubernetes](https://github.com/SlimPlanet/SlimFaas/actions/runs/50155296234) and [Linux and Windows recovery](https://github.com/SlimPlanet/SlimFaas/actions/runs/50155295780).

## Reproduction and limits

| CSV prefix | Clients | Warm-up / measured per leg | Blocks | Scenario |
| --- | ---: | ---: | ---: | --- |
| `checkwarm` | 16 | 60,000 / 400,000 | 1 | Ordinary GET |
| `checksse`, `checkchat` | 16 | 2,000 / 18,000 | 1 each | Generic SSE GET or chat POST |
| `checkmixed` | 16 | 4,800 / 48,000 | 1 | Equal parts HTTP, SSE, chat, durable POST |
| `limit16`, `limitR16` | 16 | 800 / 4,000 | 2 | Mixed Strict, balanced |
| `limit1`, `limit2` | 256 | 1,600 / 8,000 | 2 | Mixed Strict, balanced |
| `limit256s`, `limitR256s` | 256 | 1,600 / 8,000 | 2 | Mixed Strict, skewed 80/10/10 |

The CSV also retains the intermediate comparisons. `sse1/2`, `chat1/2`, `mixed1/2` and `http1` used the same workloads as their final counterparts. The shorter `warm1/2` legs took only 4–5 s (6,000 / 40,000). They missed p95 in 1/8, p99 in 1/8 and first byte in 2/8. The extended `http1` block met all limits. `strict16b`, `balanced`, `balanced2` and `strict256s` precede the waiter fix. `direct1/2` are worker controls and `probe1` is an unscored pilot. The host slept for 1,002 s during `strict256b-04`. The controller stopped without a complete client result. The first three legs are retained in the CSV and excluded from comparisons. We reran the entire block. The interrupted journal is inconclusive.

The host was an Apple M4 Pro with 14 cores and 48 GB RAM. Each leg ran three fresh persistent Native AOT gateways on loopback, one managed Fibonacci worker with `AdmissionTour=true`, and the same Release driver. Each gateway came from a clean Git archive with .NET 11.0.101. We used the same publish settings for each gateway revision.

```bash
dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 \
  -p:PublishAot=true -p:IlcGenerateDgmlFile=false -p:SkipClientAppBuild=true \
  -p:DebugType=none -p:DebugSymbols=false -p:IlcGenerateDebugInfo=false -p:StripSymbols=true
```

| Input | SHA-256 |
| --- | --- |
| main `92421fde` | `72ce2ee6582832833481c992b94221701c4f8a1d8e90215e2f8025c22f26c7a2` |
| Previous Strict `fca5ade1` | `4797a19939eb94cc6ca0d1167c7e481dc4de119115055d300bc70ee8f1dd6039` |
| Final `3d2fc630` | `fcaf428153fff768536b87bddda633a52c8ac788ac10dced987ffa9618ff39c9` |
| Intermediate `a1f0c8b1` | `2ce4fffdcb3170331c55833dd885786214324f89f1a2447723c47e008d5c90df` |
| Driver DLL | `ee99da5dc0f3e6c695f69ef84047a6f482a2db1917c6712d7e547a862e6389f6` |
| Fibonacci DLL | `dc3fc42cd73787a12f7fe15365086b1c06c6a14fc54f10212ea3b001a701f625` |

Use the [admission driver](../../benchmarking.md#per-pod-admission) with `--node-urls http://127.0.0.1:30121,http://127.0.0.1:30122,http://127.0.0.1:30123` and a new output directory per leg. Warm each gateway once before the request warm-up. Drain warm-up enqueues before measurement. For mixed traffic point `--receipts` and the worker's `Fibonacci__ReceiptDirectory` at the same fresh directory. Set both static parallelism limits to 10 and minimum idle replicas to one. Omit the admission annotation on both sides of the comparison with main. For Strict use the [demo policy](../../../slimfaas.local.yaml) with a seven-slot worker and `MaxPendingPerGateway=512`. The client timeout stays at 60 s and the server wait limit at 120 s.

The run CSV uses seconds for client duration, resource window, aggregate GC pause and delivery span. Rates count successful responses through client completion or accepted requests per second from first worker start to last completion. CPU ms/request, allocated bytes/request, sampled peak RSS in MiB and GC counts cover the three gateways through the drain. The driver, worker and supervisor run separately. Raft entries, batch operations, peer messages, peer payload and scrape bytes are totals. TCP ingress, egress and Raft-port egress are approximate byte deltas from one-second `nettop` samples over `netSec`. Raft traffic includes protocol overhead. Empty fields denote missing or inapplicable observations. `sha` identifies the uncompressed driver JSON.

All timing columns in the route CSV are milliseconds. Percentiles use linear interpolation on successful samples in each leg. `streams` combines the two event routes in mixed traffic and must not be added to the request count. `g0` to `g2` count requests assigned to each gateway. `sync99g*` and `syncMaxg*` describe synchronous completion by gateway. Direct controls bypass routing and their resource counters describe the background gateways only.
