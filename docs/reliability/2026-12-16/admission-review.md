# HTTP admission and queue drain on 16 December 2026

> This report covers an earlier preview. See the [final streaming and Strict measurements](../2026-12-17/admission-streaming.md) for the current modes and the [memory follow-up](https://github.com/SlimPlanet/SlimFaas/issues/615).

[Reproduction commands](../../benchmarking.md#queue-drain-replay) · [Ordered batching and queue invariants](../../slimdata-unified-batching.md) · [PR 614](https://github.com/SlimPlanet/SlimFaas/pull/614)

## What the measurements establish

* At width 32, doubling a Strict backlog from 5,000 to 10,000 changed queue element constructions from 12,895,628 to 51,572,504 on the original PR. The indexed version constructed 10,000 then 20,000 elements. The new implementation visits 24 attempt arrays per completed message on this path. Persistent tree updates still cost O(log N) per item.
* On three processes, Strict drained 1,000 in 5.14–5.17 s with 132–137 command-batch entries. The original PR took 9.95–10.24 s with 1,049–1,050 entries. Logical operations remained above 1,000 in all four runs. Faster application and fewer Raft proposals are separate effects.
* Trade-offs include more allocations for small ordinary queues, a slow enqueue tail in D3, and higher StrictBatched streaming first-byte p99 in the instrumented mixed block. There is no general non-regression verdict. No mixed-workload throughput advantage for StrictBatched was established.

## Scope and build identity

One Apple M4 Pro, 48 GB, macOS ARM64, .NET SDK 11.0.101. Serial Release runs on loopback with fresh persistent state for each cluster. Managed platform measurements and instrumented single-process replay are separate. Native AOT is used for correctness checks. No external broker or data service.

| Label | Product commit | Managed SlimFaas.dll SHA-256 prefix |
| --- | --- | --- |
| main | 92421fde9daf07b0a9b086141363f67cba2b5403 | 30e1e05386 |
| PR before review changes | 9a8371ed06ef7c6aef79655c29ef410630d72a9f | 9e14cb5f86 |
| new | c7605ebc4c9e5ab32f44f60fd2512f49a4276e17 | f001c721ba |

Each comparison used reference, candidate, candidate, reference in that order. Main predates admission and is compared only on disabled paths. Replay used the common probe from `ca0bce81` against each archived SlimData project. The Strict 1,000 run used driver/fixture hashes beginning `c6965348ff/9895fbf5fb`. The deferred block and subsequent controls used `e56d49d4c9/1e2d4cb1f2` with duplicate-start checks and explicit 409 accounting. Each block used identical tools for both revisions.

## Three-node HTTP queue

One independent receiver, three gateways, concurrency and function limit 32. The receiver blocks until all replicas report the entire backlog. The timer starts at release. Drain includes receipt checks and waiting for all three diagnostics gauges to reach zero. The roughly five-second refresh matters at small sizes. Throughput divides reconciled completions by this interval. End times are worker completion offsets from release in ms. Fill percentiles are client enqueue latencies in ms, measured separately. Each row reconciled one start and one successful end per accepted ID against the returned element ID, byte count and SHA-256. A successful deferred end requires callback acceptance.

* S and L use Strict with 128-byte inline requests. B uses StrictBatched with the same payload. D omits the annotation. All four have the DLQ disabled.
* F uses StrictBatched with HTTP 202 callbacks, the DLQ enabled and 2,048-byte bodies above a 1,024-byte offload threshold. This measures the success path with the policy enabled. Terminal failure and retry semantics have separate regression tests.
* L and B are single candidate scaling runs. Cross-revision comparisons at these sizes are limited to replay. The full Cartesian product of sizes, policies, payloads and faults was not run.

| Run | Build | Completed | Drain s | Msg/s | End p95 | End p99 | Last | Fill p95 | Fill p99 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| S1 | PR | 1000 | 9.947 | 100.5 | 8280 | 8585 | 8874 | 30.43 | 45.06 |
| S2 | new | 1000 | 5.139 | 194.6 | 1133 | 1181 | 1213 | 19.52 | 52.45 |
| S3 | new | 1000 | 5.166 | 193.6 | 1136 | 1174 | 1208 | 28.3 | 65.12 |
| S4 | PR | 1000 | 10.239 | 97.7 | 8695 | 9002 | 9300 | 20.38 | 54.55 |
| D1 | main | 1000 | 5.156 | 193.9 | 870 | 925 | 926 | 21.25 | 46.32 |
| D2 | new | 1000 | 4.905 | 203.9 | 872 | 925 | 941 | 23.55 | 53.15 |
| D3 | new | 1000 | 4.882 | 204.8 | 896 | 949 | 965 | 22.01 | 738.85 |
| D4 | main | 1000 | 5.154 | 194.0 | 888 | 939 | 940 | 20.77 | 43.67 |
| F1 | PR | 1000 | 14.899 | 67.1 | 9736 | 10130 | 10252 | 64.65 | 142.42 |
| F2 | new | 1000 | 9.979 | 100.2 | 7115 | 7402 | 7483 | 60.44 | 115.22 |
| F3 | new | 1000 | 10.031 | 99.7 | 7067 | 7404 | 7427 | 63.21 | 106.74 |
| F4 | PR | 1000 | 15.143 | 66.0 | 9929 | 10248 | 10365 | 56.45 | 100.2 |
| L1 | new | 5000 | 10.057 | 497.2 | 5632 | 5846 | 5912 | 16.45 | 39.6 |
| L2 | new | 10000 | 14.955 | 668.7 | 11058 | 11522 | 11635 | 15.14 | 25.98 |
| L3 | new | 50000 | 60.63 | 824.7 | 55449 | 57709 | 58307 | 13.88 | 21.51 |
| B1 | new | 5000 | 10.08 | 496.0 | 5583 | 5798 | 5865 | 16.53 | 26.72 |
| B2 | new | 10000 | 14.993 | 667.0 | 10992 | 11450 | 11550 | 14.51 | 20.46 |
| B3 | new | 50000 | 60.85 | 821.7 | 55346 | 57672 | 58258 | 13.83 | 20.84 |

### Cluster costs during drain

Raft counts command-batch proposals in the exported counter. Ops counts logical mutations, including background activity. Ops/entry is the observed mean. Wait is the final sample of the sum of last-batch maximum wait gauges across nodes. It cannot describe the wait distribution. WAL is the change in bytes since snapshot divided by three, an estimate per replica subject to scrape skew. Snapshot thresholds were raised to one million entries and 1 GiB. Allocation is the summed managed counter delta per reconciled message. GC shows generation 0/1/2 collection deltas. CPU and sampled peak aggregate working set cover the three runtimes including background work and drain. Peers counts observation requests. JSON B covers application payloads and excludes HTTP framing, headers and Raft replication. Dashes mean unavailable.

| Run | Raft | Ops | Ops/entry | Wait ms | WAL B | Alloc B/msg | GC | CPU s | MiB | Peers | JSON B |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| S1 | 1050 | 1072 | 1.02 | 1.21 | 513201 | 666292 | 38/6/3 | 8.92 | 661.8 | – | – |
| S2 | 137 | 1053 | 7.69 | 2.35 | 384512 | 168658 | 4/1/1 | 3.94 | 671.0 | 106 | 24262 |
| S3 | 132 | 1053 | 7.98 | 2.55 | 383827 | 145335 | 3/1/1 | 3.9 | 667.4 | 109 | 25028 |
| S4 | 1049 | 1073 | 1.02 | 4.66 | 513203 | 466918 | 12/2/4 | 9.48 | 674.2 | – | – |
| D1 | 144 | 148 | 1.03 | 2.15 | 110006 | 74491 | 1/0/0 | 3.74 | 611.7 | – | – |
| D2 | 146 | 150 | 1.03 | 2.54 | 110628 | 83003 | 2/0/1 | 3.63 | 620.9 | – | – |
| D3 | 148 | 152 | 1.03 | 2.44 | 111250 | 82348 | 1/0/0 | 3.83 | 614.8 | – | – |
| D4 | 146 | 150 | 1.03 | 1.39 | 110628 | 77313 | 2/0/1 | 3.8 | 624.3 | – | – |
| F1 | 1265 | 2594 | 2.05 | 2.22 | 1124853 | 2190739 | 65/8/41 | 18.23 | 724.6 | – | – |
| F2 | 973 | 2281 | 2.34 | 1.31 | 975293 | 1287632 | 22/1/52 | 14.88 | 714.9 | 163 | 38000 |
| F3 | 875 | 2289 | 2.62 | 2.55 | 960509 | 1244566 | 17/3/46 | 14.44 | 730.2 | 160 | 37166 |
| F4 | 1263 | 2585 | 2.05 | 3.1 | 1122416 | 2166747 | 63/7/46 | 18.37 | 725.2 | – | – |
| L1 | 559 | 5193 | 9.29 | 2.53 | 1888602 | 116377 | 12/2/1 | 8.13 | 752.6 | 158 | 36882 |
| L2 | 1109 | 10362 | 9.34 | 4.79 | 3770156 | 112433 | 19/3/3 | 12.99 | 830.1 | 209 | 49048 |
| L3 | 5242 | 51736 | 9.87 | 2.53 | 18792154 | 110675 | 137/13/4 | 50.6 | 1151.8 | 662 | 157704 |
| B1 | 562 | 5191 | 9.24 | 1.3 | 1888451 | 116319 | 13/2/3 | 8.38 | 739.4 | 154 | 35780 |
| B2 | 1077 | 10361 | 9.62 | 2.57 | 3765428 | 111944 | 18/3/3 | 13.59 | 851.2 | 208 | 48686 |
| B3 | 5273 | 51734 | 9.81 | 2.62 | 18795965 | 110686 | 143/9/4 | 50.43 | 1176.8 | 661 | 157560 |

The initial PR deferred run stopped with 20 callback conflicts and 980 completions for 1,000 starts. Its integrity check is **inconclusive**. The fixture then allowed up to ten attempts on explicit 409 only, 100 ms apart with the same proof. F1 and F4 recorded 476 and 465 rejected calls respectively. F2 and F3 recorded zero. These rejected calls contribute to the different counts of logical operations. No retry follows an uncertain response.

D3 had a 738.85 ms p99 during fill versus 46.32 and 43.67 ms on the references. The other candidate p99 was 53.15 ms. The candidate allocated about 82–83 kB per ordinary drained message versus 74–77 kB. Small ordinary queues carry index overhead. The sample does not establish a negligible overhead for all admission-disabled workloads.

## Ordered application replay

Width 32, seeded state, one producer, warm-up excluded. Each row checks the returned IDs, attempt ordinals and bytes and verifies an empty queue on completion. D means Default, S Strict and B StrictBatched. A plus sign enables the DLQ and deferred settlement. The soft limits were 6 s for D, 12 s for S, 5 s for B+ and 8 s for the extra S+ and B runs. Expiry is checked between cycles. Every partial result is **inconclusive** and excluded from rate comparisons.

Reads counts accesses to attempt arrays, including repeats. Copies counts element constructors, including changed elements. This instrumentation cannot count internal tree nodes or array reference copies. In particular main can rebuild arrays without constructing any elements. B/msg measures allocations during the timed region. CPU is process time, MiB is whole-process peak RSS from macOS `/usr/bin/time -l` including setup, and p95/p99 are milliseconds per pop and settlement cycle. These microbenchmarks exclude transport, disks and elections.

| Run | Mode | Build | Size | Done | s | Msg/s | Copies | Reads | B/msg | CPU ms | MiB | GC | p95 | p99 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | S | PR | 1000 | 1000 | 0.1048 | 9545 | 516628 | 610268 | 88297 | 105 | 70.7 | 10/1/0 | 6.33 | 6.98 |
| 2 | S | PR | 5000 | 5000 | 0.7838 | 6380 | 12895628 | 14926268 | 351868 | 825 | 90.2 | 210/165/3 | 24.86 | 32.07 |
| 3 | S | PR | 10000 | 10000 | 1.9102 | 5235 | 51572504 | 59540024 | 681139 | 2245 | 95.0 | 819/777/7 | 12.18 | 35.57 |
| 4 | S | PR | 50000 | 1312 | 12.1483 | – | 66763744 | 76899600 | 6523610 | 12300 | 201.4 | 1309/1308/417 | 320.93 | 340.63 |
| 5 | S | new | 1000 | 1000 | 0.0189 | 52991 | 2000 | 24000 | 13477 | 19 | 71.0 | 1/1/0 | 0.89 | 1.47 |
| 6 | S | new | 5000 | 5000 | 0.0927 | 53936 | 10000 | 120000 | 13916 | 93 | 78.9 | 8/0/0 | 0.75 | 0.95 |
| 7 | S | new | 10000 | 10000 | 0.1962 | 50972 | 20000 | 240000 | 14103 | 197 | 96.6 | 16/0/0 | 0.94 | 1.19 |
| 8 | S | new | 50000 | 50000 | 1.1017 | 45383 | 100000 | 1200000 | 14638 | 1266 | 135.6 | 87/3/0 | 0.95 | 1.44 |
| 9 | S | new | 1000 | 1000 | 0.0185 | 54076 | 2000 | 24000 | 13480 | 19 | 71.0 | 1/1/0 | 0.88 | 1.47 |
| 10 | S | new | 5000 | 5000 | 0.0922 | 54212 | 10000 | 120000 | 13917 | 92 | 79.1 | 8/0/0 | 0.74 | 1.18 |
| 11 | S | new | 10000 | 10000 | 0.1913 | 52273 | 20000 | 240000 | 14100 | 198 | 96.9 | 16/0/0 | 0.9 | 1.09 |
| 12 | S | new | 50000 | 50000 | 1.1 | 45454 | 100000 | 1200000 | 14638 | 1266 | 135.5 | 87/3/0 | 1.04 | 1.41 |
| 13 | S | PR | 1000 | 1000 | 0.1042 | 9596 | 516628 | 610268 | 88297 | 104 | 70.5 | 10/1/0 | 6.09 | 6.9 |
| 14 | S | PR | 5000 | 5000 | 0.8479 | 5897 | 12895628 | 14926268 | 351872 | 903 | 90.2 | 210/165/3 | 25.37 | 32.02 |
| 15 | S | PR | 10000 | 10000 | 1.8507 | 5403 | 51572504 | 59540024 | 681144 | 2188 | 97.0 | 818/772/6 | 11.92 | 16.4 |
| 16 | S | PR | 50000 | 1280 | 12.0128 | – | 65156480 | 75048320 | 6525732 | 12177 | 204.3 | 1282/1281/410 | 320.14 | 357.44 |
| 17 | D | main | 1000 | 1000 | 0.002 | 488830 | 0 | 57384 | 1163 | 2 | 59.1 | 0/0/0 | 0.09 | 0.09 |
| 18 | D | main | 5000 | 5000 | 0.0349 | 143135 | 0 | 1224384 | 2162 | 35 | 80.3 | 1/1/0 | 0.18 | 2.38 |
| 19 | D | main | 10000 | 10000 | 0.0789 | 126780 | 0 | 4792512 | 3411 | 79 | 85.7 | 4/1/0 | 0.26 | 1.78 |
| 20 | D | main | 50000 | 50000 | 1.0371 | 48213 | 0 | 117712512 | 13415 | 1423 | 119.0 | 40/33/32 | 1.54 | 2.58 |
| 21 | D | new | 1000 | 1000 | 0.0071 | 141191 | 2000 | 20000 | 4398 | 7 | 63.0 | 0/0/0 | 0.3 | 0.6 |
| 22 | D | new | 5000 | 5000 | 0.0349 | 143163 | 10000 | 100000 | 4823 | 35 | 71.8 | 2/0/0 | 0.25 | 0.53 |
| 23 | D | new | 10000 | 10000 | 0.0783 | 127650 | 20000 | 200000 | 5011 | 78 | 88.6 | 5/0/0 | 0.25 | 0.66 |
| 24 | D | new | 50000 | 50000 | 0.47 | 106394 | 100000 | 1000000 | 5476 | 487 | 129.1 | 32/2/0 | 0.37 | 1.0 |
| 25 | D | new | 1000 | 1000 | 0.0066 | 151727 | 2000 | 20000 | 4400 | 7 | 63.1 | 0/0/0 | 0.25 | 0.43 |
| 26 | D | new | 5000 | 5000 | 0.0354 | 141209 | 10000 | 100000 | 4824 | 35 | 71.6 | 2/0/0 | 0.27 | 0.57 |
| 27 | D | new | 10000 | 10000 | 0.0791 | 126489 | 20000 | 200000 | 5007 | 79 | 88.8 | 5/0/0 | 0.25 | 0.68 |
| 28 | D | new | 50000 | 50000 | 0.4642 | 107707 | 100000 | 1000000 | 5475 | 475 | 128.9 | 32/2/0 | 0.36 | 0.91 |
| 29 | D | main | 1000 | 1000 | 0.002 | 488687 | 0 | 57384 | 1163 | 2 | 59.2 | 0/0/0 | 0.09 | 0.12 |
| 30 | D | main | 5000 | 5000 | 0.0358 | 139740 | 0 | 1224384 | 2162 | 36 | 80.4 | 1/1/0 | 0.17 | 2.68 |
| 31 | D | main | 10000 | 10000 | 0.0849 | 117810 | 0 | 4792512 | 3411 | 85 | 85.6 | 4/1/0 | 0.28 | 2.05 |
| 32 | D | main | 50000 | 50000 | 0.9814 | 50948 | 0 | 117712512 | 13412 | 1396 | 118.6 | 40/33/32 | 1.45 | 2.12 |
| 33 | B+ | PR | 1000 | 1000 | 0.4523 | 2211 | 2049660 | 3763076 | 367788 | 481 | 78.1 | 43/1/0 | 26.68 | 33.45 |
| 34 | B+ | PR | 5000 | 5000 | 2.6362 | 1897 | 50873660 | 91630076 | 1589771 | 3093 | 96.4 | 950/811/7 | 46.86 | 58.73 |
| 35 | B+ | PR | 10000 | 2240 | 5.033 | – | 80849440 | 145108320 | 5487855 | 5482 | 138.1 | 1473/1469/5 | 207.18 | 286.02 |
| 36 | B+ | PR | 50000 | 160 | 5.9859 | – | 32450960 | 58176480 | 30564639 | 6371 | 211.0 | 685/520/150 | 1359.92 | 1359.92 |
| 37 | B+ | new | 1000 | 1000 | 0.0385 | 25986 | 2000 | 41000 | 27100 | 39 | 71.6 | 3/1/0 | 1.49 | 2.23 |
| 38 | B+ | new | 5000 | 5000 | 0.2057 | 24311 | 10000 | 205000 | 27646 | 207 | 80.6 | 16/0/0 | 1.58 | 2.17 |
| 39 | B+ | new | 10000 | 10000 | 0.4624 | 21625 | 20000 | 410000 | 27882 | 483 | 101.2 | 33/0/0 | 1.84 | 1.97 |
| 40 | B+ | new | 50000 | 50000 | 1.6392 | 30503 | 100000 | 2050000 | 28300 | 2135 | 137.6 | 169/1/0 | 1.77 | 2.22 |
| 41 | B+ | new | 1000 | 1000 | 0.0379 | 26369 | 2000 | 41000 | 27096 | 38 | 71.6 | 3/1/0 | 1.44 | 2.24 |
| 42 | B+ | new | 5000 | 5000 | 0.2244 | 22280 | 10000 | 205000 | 27652 | 229 | 81.0 | 16/0/0 | 1.84 | 2.06 |
| 43 | B+ | new | 10000 | 10000 | 0.4656 | 21479 | 20000 | 410000 | 27880 | 516 | 101.6 | 33/0/0 | 1.86 | 2.01 |
| 44 | B+ | new | 50000 | 50000 | 1.6109 | 31039 | 100000 | 2050000 | 28280 | 2147 | 137.5 | 169/1/0 | 1.88 | 2.27 |
| 45 | B+ | PR | 1000 | 1000 | 0.5317 | 1881 | 2049660 | 3763076 | 367939 | 579 | 75.0 | 43/1/0 | 28.15 | 31.65 |
| 46 | B+ | PR | 5000 | 5000 | 2.664 | 1877 | 50873660 | 91630076 | 1589626 | 3121 | 94.1 | 950/822/7 | 44.84 | 57.65 |
| 47 | B+ | PR | 10000 | 2208 | 5.0064 | – | 79837968 | 143292576 | 5497487 | 5457 | 137.5 | 1453/1449/3 | 196.34 | 284.88 |
| 48 | B+ | PR | 50000 | 160 | 6.0863 | – | 32450960 | 58176480 | 30564743 | 6498 | 203.0 | 687/522/152 | 1357.77 | 1357.77 |
| 49 | S+ | new | 1000 | 1000 | 0.0407 | 24578 | 2000 | 41000 | 27105 | 41 | 71.7 | 3/1/0 | 1.63 | 2.43 |
| 50 | S+ | new | 5000 | 5000 | 0.2163 | 23112 | 10000 | 205000 | 27642 | 228 | 77.8 | 16/0/0 | 1.65 | 2.4 |
| 51 | S+ | new | 10000 | 10000 | 0.4441 | 22516 | 20000 | 410000 | 27874 | 467 | 101.2 | 33/0/0 | 1.74 | 1.87 |
| 52 | S+ | new | 50000 | 50000 | 1.6009 | 31232 | 100000 | 2050000 | 28278 | 2135 | 137.8 | 169/1/0 | 1.9 | 2.28 |
| 53 | B | new | 1000 | 1000 | 0.0186 | 53821 | 2000 | 24000 | 13480 | 19 | 71.0 | 1/1/0 | 0.85 | 1.48 |
| 54 | B | new | 5000 | 5000 | 0.0908 | 55090 | 10000 | 120000 | 13917 | 91 | 75.1 | 8/0/0 | 0.75 | 0.98 |
| 55 | B | new | 10000 | 10000 | 0.1915 | 52223 | 20000 | 240000 | 14103 | 193 | 96.6 | 16/0/0 | 0.84 | 1.04 |
| 56 | B | new | 50000 | 50000 | 1.1084 | 45109 | 100000 | 1200000 | 14638 | 1274 | 134.7 | 87/3/0 | 0.93 | 1.41 |

The first Strict 10,000 run used 626 producer batches with 10,313 logical operations on both implementations. It allocated 681,139 B/completion on the PR and 14,103 on the new implementation. The 50,000 references timed out. For Default at 1,000, replay increased from 2 to about 7 ms. At 50,000, it fell from 0.98–1.04 s to 0.46–0.47 s with a higher process peak in the candidate. Snapshot export and index rebuild remain whole-queue operations. Retry, expiry and DLQ work also depend on how many entries become due.

## Capacity reuse and observation transport

For the isolated synchronous replay each run applied 10,000 acquire/release pairs in 626 producer batches with 20,000 logical operations. All slots were checked for release. Strict took 232.6 and 227.7 ms at 22,976 B/pair. StrictBatched took 88.9 and 85.8 ms at 7,553 B/pair. This is a state-machine benefit only. Locally reusing grants across a partition could overlap a committed revocation or capacity reduction. A gateway crash or elapsed lease cannot prove that the backend stopped. Both modes keep consensus validation of every use and release.

The loopback transport probe uses one Kestrel process, two reporting followers, 100 initially active functions each and a changing busy counter. Both send the same 48 sequenced pages with the same adaptive delay. Durations include cold connections. JSON bytes exclude framing and headers.

| Transport | Requests | JSON B | CPU ms | Alloc B | p95 ms | p99 ms |
| --- | --- | --- | --- | --- | --- | --- |
| Pooled HTTP/1.1 | 48 | 21788 | 724 | 1546824 | 2.80 | 42.19 |
| Duplex h2c | 2 | 21788 | 724 | 1616264 | 5.91 | 8.26 |
| Duplex h2c | 2 | 21788 | 731 | 1643792 | 6.28 | 9.42 |
| Pooled HTTP/1.1 | 48 | 21788 | 808 | 1514056 | 3.29 | 32.52 |

**Correction to the original comparison.** Duplex opened the stream and received response headers before the first page timer started. The HTTP/1.1 timer included connection setup. The original p99 values cannot establish a cold latency advantage. The request counts and JSON lengths remain valid.

The [revised probe](../../benchmarking.md#per-pod-admission) compares HTTP/1.1 POSTs, h2c POSTs and duplex h2c. Each of the two reporters starts its cold timer before opening the connection and stops it after validating the first ACK. Only the remaining 46 pages enter the warm percentiles. The Linux reliability job records both orders, CPU, allocations and HTTP wire bytes in the transport JSONL files. These short loopback samples cannot establish a general transport winner. The production path uses adaptive POSTs with protocol negotiation and a dedicated pool. Duplex remains experimental. DotNext Raft stays on HTTP/1.1.

## Leader sample paging under concurrent publication

The follow-up compared `a1439574` with `8ec601d0` on the same host. Both used the `peer-probe --samples` source from `9d575204` (SHA-256 prefix `0580340ca3`), with managed Release runtime hashes `f6162cc586` and `81778a2f2a`. The reader requests pages of 128 from cursor zero. A second thread updates a separate pod once per page. Each process warms up once, then checks the identity and order of all seeded samples over eight full refreshes. Each pair of values below follows the run order within a revision. The overall sequence was reference, candidate, candidate, reference.

| Pods | Runtime | Pages | Exchange bytes per refresh | Exchange ms per refresh | Sample age p95 / p99 ms by run | Publication p99 ms |
| ---: | --- | ---: | ---: | ---: | --- | ---: |
| 5,000 | Reference | 40 | 3,713,192 | 7.16 / 6.69 | 15 / 17 and 14 / 16 | 0.263 / 0.211 |
| 5,000 | Indexed | 40 | 102,728 | 0.57 / 0.58 | 16 / 18 and 14 / 17 | 0.030 / 0.030 |
| 10,000 | Reference | 79 | 14,451,896 | 20.27 / 20.48 | 21 / 22 and 22 / 23 | 0.985 / 1.391 |
| 10,000 | Indexed | 79 | 205,144 | 1.05 / 1.40 | 16 / 18 and 15 / 17 | 0.026 / 0.030 |

All 480,000 measured samples arrived in order. The index maintains one current local publication per pod and seeks past each acknowledged cursor. Exchange allocation counts only the reader thread inside the leader call. Age includes seeding and waiting for earlier pages. At 5,000 pods age was similar despite fewer reader allocations. The index adds work and retained memory on publication. This in-memory probe excludes serialization, transport, polling delays and production scrape scheduling. It cannot establish end-to-end freshness or overall non-regression.

## Warm and mixed HTTP

Warm uses 3,000 ordinary calls with the annotation absent. Mixed uses 240 calls divided equally among HTTP, SSE, streaming chat and durable enqueues. One prepublished Fibonacci worker and three warmed gateways, concurrency 16. Response rate includes 202s before drain. p95 and p99 are response times in ms. First p99 covers first body byte for the two streaming routes. CPU ms and allocated B are per successful client response, including queue drain. MiB is sampled peak aggregate working set. Diagnostics updates can lag process samples.

| Run | Mode | Build | Resp/s | p95 | p99 | First p99 | CPU ms | MiB | Alloc B | Raft | Ops |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 01 | Default | main | 925.0 | 23.3 | 24.6 | – | 1.78 | 554.3 | 20433 | 11 | 28 |
| 02 | Default | new | 901.5 | 23.7 | 27.2 | – | 1.53 | 550.6 | 21289 | 16 | 24 |
| 03 | Default | new | 1020.2 | 18.9 | 22.2 | – | 1.41 | 553.0 | 20685 | 15 | 23 |
| 04 | Default | main | 1025.3 | 18.2 | 22.4 | – | 1.53 | 557.3 | 22680 | 22 | 23 |
| 05 | Strict | PR | 92.0 | 544.1 | 1014.5 | 1009.2 | 28.57 | 600.7 | 483564 | 284 | 834 |
| 06 | Strict | new | 95.2 | 571.1 | 787.1 | 729.0 | 26.82 | 594.4 | 477463 | 257 | 836 |
| 07 | Strict | new | 94.9 | 615.4 | 850.6 | 796.9 | 26.64 | 597.7 | 493589 | 269 | 878 |
| 08 | Strict | PR | 93.5 | 524.5 | 905.9 | 916.7 | 30.35 | 600.6 | 481084 | 283 | 807 |
| 09 | StrictBatched | PR | 97.2 | 608.9 | 772.4 | 716.0 | 29.25 | 600.2 | 503249 | 278 | 924 |
| 10 | StrictBatched | new | 94.1 | 579.2 | 911.2 | 863.7 | 27.91 | 604.8 | 466620 | 264 | 836 |
| 11 | StrictBatched | new | 96.8 | 593.2 | 785.4 | 767.4 | 29.53 | 610.2 | 463948 | 278 | 851 |
| 12 | StrictBatched | PR | 98.6 | 589.7 | 929.4 | 814.1 | 27.2 | 592.7 | 463893 | 269 | 837 |

All client calls succeeded. The mixed runs reached zero backlog with 60 compute logs each. The aggregate count cannot establish per-ID integrity, so these rows are **inconclusive**. Warm mean throughput was 975.1 responses/s on main and 960.9 on the candidate. Run-to-run variation exceeds the difference. StrictBatched mixed throughput and tails do not justify a general speedup claim.

### Separate mixed run with independent receipts

The next block uses the same traffic mix with driver and Fibonacci SHA-256 prefixes `4455df7b3e` and `d03c06cb07`. Enable `Fibonacci__ReceiptDirectory` on the worker and pass the same directory with `--receipts`. This adds two synchronous journal flushes to each compute execution. Compare only within this block. Each of the eight rows reconciled 60 distinct accepted IDs with 60 starts and 60 completions, checking queue ID, payload length and hash. SSE latency is measured on the client. The worker ledger covers queued executions only.

| Run | Mode | Build | Resp/s | p95 | p99 | First p99 | CPU ms | MiB | Alloc B | Raft | Ops |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 01 | Strict | PR | 94.0 | 562.5 | 760.4 | 973.1 | 30.63 | 620.8 | 620684 | 297 | 888 |
| 02 | Strict | new | 96.6 | 577.3 | 762.4 | 724.7 | 31.71 | 627.9 | 639968 | 296 | 889 |
| 03 | Strict | new | 91.3 | 554.1 | 907.3 | 856.3 | 27.98 | 608.2 | 636441 | 293 | 902 |
| 04 | Strict | PR | 93.4 | 664.0 | 919.5 | 955.5 | 29.31 | 604.3 | 608451 | 297 | 838 |
| 05 | StrictBatched | PR | 94.2 | 665.6 | 885.9 | 830.5 | 30.56 | 614.5 | 663720 | 314 | 935 |
| 06 | StrictBatched | new | 90.6 | 553.0 | 920.4 | 1242.1 | 29.84 | 610.3 | 586586 | 296 | 901 |
| 07 | StrictBatched | new | 95.2 | 583.8 | 917.6 | 1112.2 | 28.13 | 607.4 | 628102 | 288 | 922 |
| 08 | StrictBatched | PR | 97.3 | 569.2 | 821.0 | 675.7 | 29.83 | 613.0 | 598342 | 284 | 888 |

In this block StrictBatched first-byte p99 rose from 830.5 and 675.7 ms on the references to 1,242.1 and 1,112.2 ms. Strict moved in the opposite direction. These small samples include time spent waiting for admission. The higher tail remains a regression signal even though delivery reconciliation passed.

## Review follow-up on the Native AOT runtime

The runtime from `8ec601d0` (macOS ARM64 executable SHA-256 prefix `79451d588d`) and driver from `9d575204` passed the following correctness checks on three fresh local nodes per run.

* Two StrictBatched mixed repetitions at concurrency eight each completed 64 requests with zero failures. Each included 16 SSE feeds and 16 chat streams with verified final events. The independent worker ledger matched all 16 enqueues in each repetition. The report grouped repetitions 1 and 2 as `OBSERVED`.
* A separate StrictBatched backlog with deferred callbacks, DLQ and offload matched 128 of 128 deliveries at concurrency eight. The node logs include transient leader-unavailable errors on queue state reads. The driver reported no drain error and the exported report had no evidence gaps.
* The failover exercise observed nine concurrent streams in Local and seven in each strict mode. The strict cases each delivered the queued request once after election and detected the truncated HTTP/2 stream.

These checks cover integrity. The earlier throughput and resource figures retain their original revision identities.

## Fault and recovery checks

* A macOS ARM64 Native AOT publication drove the built-in seven-slot worker through three real gateways. The initial cold Local pass did not establish the six occupied slots in time. After warming every gateway, Local reached nine concurrent streams. Strict and StrictBatched each held seven during leader suspension and election, returned two 503s, kept one queued request pending and delivered it once. The h2c truncation check required the ready prefix and HTTP 200 followed by a transport error.
* In a separate Linux ARM64 VM, the managed build ran in an isolated network namespace. An OUTPUT rule dropped loopback TCP traffic to all three Raft listeners while the worker and HTTP endpoints stayed up. Each strict mode returned 503 without a compute receipt, then served a complete SSE response and exactly one successful control POST after restoration. The first Strict run passed the request checks but timed out during process teardown because the background wrapper inherited an ignored interrupt. Both modes were repeated with SIGTERM and clean shutdown. This tests complete loss of quorum. Asymmetric packet loss and every crash timing remain outside that result.
* A disposable kind cluster used three gateways, the demo policy and the two demo workloads. The four integrated Bruno steps passed. BroadcastAll, BroadcastAny and HTTP/2 worker traffic were verified across pod replacement. This was a correctness exercise with unrelated dependencies removed.
* Separate regression tests cover mixed queue keys, cached producer replies, snapshots, retries, stale proofs, delayed responses with offloaded bodies, idle-slot reclamation, pressure and activity read barriers. A lease expiry alone cannot settle uncertain execution.

## Attempt ownership and retained contracts

The [Linux comparison](https://github.com/SlimPlanet/SlimFaas/actions/runs/49916018982/job/153841790159#step:6:1) ran managed Release builds of `d94c107f` (before) and `9ded4119` (after, runtime from `b3e11312`). The [controller and exact manifest inputs](https://github.com/SlimPlanet/SlimFaas/blob/9ded41191f1e8cee0b8e5faa7062e827ebdae324/.bin/comparison614.py) and [build commands](https://github.com/SlimPlanet/SlimFaas/blob/9ded41191f1e8cee0b8e5faa7062e827ebdae324/.github/workflows/slimdata-local-chaos.yml) are pinned to the measurement commit. The controller used the same worker and driver on one runner, with three new gateways per run. Default omitted the annotation. Each 240-request block used concurrency 16, split equally between short HTTP, raw SSE, streaming chat and queued HTTP. Each mode ran in reference, candidate, candidate, reference order and repeated once when the enclosing references disagreed on a threshold.

**Delivery passed.** The driver verified HTTP status, complete streams and queue drain. A separate reconciliation matched 1,680 queue IDs and client IDs to exactly 1,680 starts and 1,680 completions with the expected function, byte count and SHA-256. All 6,720 client requests succeeded. Initial and final counters covered the same three processes in each run. The [raw archive](https://github.com/SlimPlanet/SlimFaas/actions/runs/49916018982/artifacts/17054921023) has a 14-day retention period and SHA-256 `117e6971262a5d789386203a83f36bff398d010177d2e6cbd7dee8337f5d35ed`.

**The mixed performance screen did not pass overall.** The table shows arithmetic means of per-run values. Latencies are milliseconds. First byte covers streaming responses. Client throughput and latency stop before queue drain. CPU, allocation and RSS cover the gateways including background work, drain and diagnostics refresh. CPU and allocated bytes use successful client responses as the denominator. The CPU window is much longer than the short Default request burst.

| Mode | Build | Runs | Responses/s | p95 | p99 | First byte p99 | CPU ms/response | Peak RSS MiB | Allocated B/response |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Default | old | 4 | 449.0 | 62.3 | 99.4 | 49.6 | 29.27 | 494.9 | 230951 |
| Default | new | 4 | 449.7 | 67.7 | 124.9 | 44.5 | 29.84 | 491.6 | 233297 |
| Local | old | 4 | 215.5 | 319.5 | 389.0 | 350.1 | 29.19 | 500.1 | 260899 |
| Local | new | 4 | 206.4 | 316.5 | 409.5 | 369.8 | 27.81 | 497.5 | 263894 |
| Strict | old | 4 | 87.8 | 620.3 | 1186.0 | 1041.3 | 30.62 | 523.3 | 548608 |
| Strict | new | 4 | 86.6 | 637.9 | 1133.0 | 1086.3 | 32.27 | 525.1 | 509846 |
| StrictBatched | old | 2 | 87.2 | 603.8 | 986.2 | 1035.3 | 30.73 | 523.9 | 517350 |
| StrictBatched | new | 2 | 85.3 | 626.1 | 913.2 | 972.5 | 31.08 | 514.6 | 495375 |

The second table gives means per run. Entries count command batches and operations count logical mutations. WAL bytes are the change in bytes since snapshot summed across nodes and divided by three. This approximates stored log traffic per node and excludes network framing. Peer bytes count application payloads. A dash indicates no exported counter for that mode.

| Mode | Build | Entries | Operations | WAL B/node | Peer reports | Peer B |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Default | old | 70.5 | 139.5 | 67021 | – | – |
| Default | new | 69.3 | 140.0 | 67014 | – | – |
| Local | old | 92.3 | 155.3 | 73742 | 73.0 | 25353 |
| Local | new | 92.3 | 155.3 | 73477 | 72.0 | 25080 |
| Strict | old | 275.0 | 946.0 | 394147 | 94.3 | 36540 |
| Strict | new | 259.5 | 891.5 | 372028 | 94.8 | 37156 |
| StrictBatched | old | 263.5 | 903.5 | 376212 | 95.0 | 37020 |
| StrictBatched | new | 254.0 | 900.5 | 374805 | 95.5 | 37429 |

Comparing each candidate to both enclosing references with a 10% throughput and latency threshold exposed these failures.

* Default run 6 reached 389.5 responses/s and p99 of 209 ms. Its four slowest requests were queue submissions. Their response times ranged from 205 to 216 ms. The other three candidate runs had p99 between 89 and 104 ms.
* Local run 15 missed throughput and p95. Strict run 18 missed p95. Strict run 22 missed p99 and streaming first byte.
* StrictBatched passed this short screen. No candidate exceeded the 20% CPU, 10% RSS or double-entry limits against both references. Variation between runs makes attribution of the latency spikes inconclusive. The results do not establish a general throughput gain.

### Completion and saturation probes

[Before](https://github.com/SlimPlanet/SlimFaas/actions/runs/49906911047/job/153809111577#step:15:1) and [after](https://github.com/SlimPlanet/SlimFaas/actions/runs/49916018982/job/153841790464#step:15:1) used separate Linux runners and the [same probe sizes](../../benchmarking.md#per-pod-admission). Elapsed times are descriptive. The allocation counts cover the interpreter on the calling thread. Each row represents eight drains with one protected sibling per success. All runs preserved every sibling, validated individual replies and visited zero protected expiry records.

| Successes | Group width | Before B/drain | After B/drain | Before ms | After ms | After record reads | After encoded B |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 | 128 | 27,883,251 | 13,349,232 | 29.18 | 24.83 | 2,000 | 336 |
| 2,000 | 128 | 90,042,332 | 27,645,537 | 116.31 | 46.29 | 4,000 | 672 |
| 1,000 | 1,000 | 13,258,176 | 13,333,776 | 22.56 | 21.14 | 2,000 | 42 |
| 2,000 | 2,000 | 27,079,074 | 27,756,302 | 50.60 | 53.88 | 4,000 | 42 |

A 128-wide drain used to decode and rewrite all surviving proofs on every group. Doubling both populations increased allocations 3.23 times. With individual rows the increase was 2.07 times. Each success reads a transport and a contract. The 42-byte header in this fixture has no pod list or live synchronous grants. Encoded bytes exclude keys, queue updates, snapshots and Raft framing. The one-group control allocated slightly more after the change. These measurements do not show a benefit for all workloads.

* In 32 filtered proposals, one succeeded and 31 were refused for both populations. Allocated bytes per round went from 8,048,560 to 43,304 at 1,000 protected items and from 16,165,968 to 43,408 at 2,000.
* For 100 blocked queues at 100 and 200 pods, replaying the old scan order decoded 200,000 unrelated active deliveries and allocated 60,744,024 bytes. Checking eligibility first decoded zero and allocated 3,200 bytes. The separate Local waiter probe allocated zero in both builds.
* Saturated selection rejected all 64 single-worker and 512 eight-worker checks per pass at both pod counts. The first candidate increased shared selection allocations from 112 to 152 bytes. This led to a follow-up that checks the synchronous grant list directly before enumerating mixed charges. The mixed table above predates this adjustment.
* Two HTTP/2 polling runs per revision exchanged 48 reports and 24,092 application bytes per run. Wire totals were 30,607 and 30,598 bytes before, then 30,643 in both candidate runs. The loopback transport control uses a fixed connection pool and accelerated cadence.
