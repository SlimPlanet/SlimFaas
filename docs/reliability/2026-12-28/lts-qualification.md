# LTS performance and recovery checks on 28 December 2026

The [subsequent queue dispatch replay](lts-dequeue.md) measures the worker change and the remaining release failures.

**Keep [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) open.** All four comparisons after the 60-second steady tests failed the 4 KiB asynchronous burst. At concurrency 64, HTTP p95 increased by 11.75% to 54.17% against the two references. Every steady and paced case passed in this block. The [previous 503s](lts-follow-up.md) did not recur in the clean Local replay. The recovery tests found repeated deliveries and uncertain client outcomes.

The [draft PR](https://github.com/SlimPlanet/SlimFaas/pull/643) builds on [#642](https://github.com/SlimPlanet/SlimFaas/pull/642) at `07d20cb8`. The native candidate was `3240246b`. Reference `799f6044` is a local build of `bfa2de56` with the same dependency versions and diagnostic marker ordering. The comparison includes the changes from #642 and the Local fixes. It cannot attribute a difference to one of them. The [0.94.0 comparison](lts-performance.md) used different builds.

## P0. Local admission

A discovery change could invalidate the selected pod before any request bytes left the gateway. The regression test reproduced a 503 for an unread POST and a 503 on cancellation. The gateway now releases the invalid selection and may choose once more under the original monotonic deadline. It requires Local mode and evidence that application transmission has not begun. Cancellation, expiry, a policy change or a started send cannot trigger another application attempt. A released slot wakes one waiter for the same function. A new capacity sample wakes all its waiters.

The clean replay used three gateways, three Fibonacci workers, Local admission and concurrency 32. Each role warmed up for 2,400 requests and measured 15,000 each of ordinary GET, SSE, streaming chat POST and async enqueue. Both streaming endpoints used a 50 ms delay.

| Mean of two roles per build | Reference | Candidate |
| --- | ---: | ---: |
| Successful requests/s | 809.39 | 822.58 |
| End-to-end p99, ms | 131.87 | 120.33 |
| First byte p99, ms | 105.23 | 92.69 |
| CPU ms per success | 2.162 | 2.151 |
| Mean sampled peak RSS, MiB | 548.94 | 553.45 |

All 240,000 requests succeeded. All 60,000 queued IDs matched independent receipts, lengths and SHA-256 digests. The ranges overlap at 817–824 requests/s. The earlier drop did not reproduce. These four runs alone cannot establish a lasting speedup. See [role summaries](qualification/admission.csv), [routes](qualification/local-paths.csv), [waits](qualification/local-pressure.csv) and [10-second windows](qualification/local-windows.csv).

An earlier attempt recorded the final metrics GET status of 200 as the driver's exit code. The original four failed execution markers and JSON remain in `mixed` with an **INCONCLUSIVE** publication. One candidate reselection was observed there. The replay wrapper recorded the driver exit separately. The table uses only `mixed2`, with four zero exits and no observed reselections. Focused tests exercise the handoff directly.

## P1. Queue latency and memory

### Burst profile

A separate traced run joined every measured ID for 100 paced messages and a burst of 1,000. The join used enqueue and dequeue operations, batch identifiers, Raft term and index, transport entry and response headers. Every ID had one observed transport entry. The largest mean interval in the burst was 43.14 ms from committed enqueue to sending the dequeue operation. Enqueue send to apply averaged 14.34 ms, dequeue send to apply 12.30 ms and transport to headers 2.27 ms. The [trace](qualification/trace.csv) includes logging overhead. It identifies where requests waited on the candidate. A matched reference trace would be needed to explain the difference between builds.

We varied only `SlimData__QueueMutationMaxWaitMilliseconds` on the candidate in the order 5, 1, 1, 5 ms, two repetitions per role with tracing off. These [sensitivity measurements](qualification/tuning.csv) use 100 paced messages and 1,000 per burst.

| Mean of four observations | 5 ms | 1 ms |
| --- | ---: | ---: |
| Paced arrival p95, ms | 27.83 | 20.70 |
| Burst arrival p95, ms | 116.09 | 126.93 |
| Burst accepted/s | 2,336 | 2,214 |
| Composite Raft entries per burst | 44 | 46.25 |

Keep 5 ms. The shorter wait improved paced latency at the cost of burst latency and more Raft entries. The next experiment should compare time waiting for the first dequeue batch on both builds, separating the HTTP enqueue response from delivery and tracking batch size and concurrent snapshots.

### Two 30-cycle runs

Each series kept the same three processes alive across ten rounds of 1,000, 5,500 and 10,000 messages. The gate held the receiver until all three nodes reported the target queue depth. Each drain returned all three depths to zero. The [delayed snapshot series](qualification/queue-delayed.csv) and [default series](qualification/queue-cycles.csv) each reconciled 165,000 distinct per-cycle messages by function, queue ID, payload length and SHA-256. No collection was forced.

| Three-node sum, MiB | Delayed snapshots | Shipped defaults |
| --- | ---: | ---: |
| Initial idle RSS | 326.2 | 328.0 |
| RSS after cycle 15 and 15 s idle | 898.6 | 598.7 |
| RSS after cycle 30 and 15 s idle | 1,221.2 | 614.5 |
| RSS after cycle 30 and 60 s idle | 1,217.4 | 577.6 |
| Managed heap after 60 s | 188.7 | 97.1 |
| GC committed after 60 s | 426.6 | 312.8 |
| WAL bytes since snapshot in MiB after 60 s | 474.2 | 0.008 |
| Resident mapped files from vmmap after 60 s | 533.6 | 6.6 |

The backlog fixture delays snapshots to 1,000,000 entries or 1 GiB. With the shipped 500 entries or 32 MiB, 15-second idle RSS stayed between 586 and 647 MiB over the final 15 cycles. The [cooldown samples](qualification/retention.csv) show mapped files accounting for much of the difference. The managed heap and GC committed memory also changed. The measurements support keeping the default thresholds. The observed plateau covers only these 30 cycles.

## P2. HTTP non-regression

### Extended paced workload

All roles used 4 KiB at concurrency 16 for 60 seconds per steady path after five seconds of warm-up. Each role then sent 600 paced messages at concurrency 1 with a 100 ms delay between calls, 1,000 burst messages at concurrency 64 and 200 scale-out messages. The new controller option changes the count for the paced test only. The driver still defaults to 100.

| Reference vs candidate | Burst accepted/s change | HTTP p95 change | Arrival p95 change | Pair verdict |
| --- | ---: | ---: | ---: | --- |
| A1 vs B2 | −9.92% | +15.07% | +22.69% | FAIL |
| A1 vs B3 | −7.62% | +54.17% | +7.56% | FAIL |
| A4 vs B2 | −12.77% | +11.75% | −3.79% | FAIL |
| A4 vs B3 | −10.55% | +49.72% | −15.65% | FAIL |

HTTP burst p95 was 58.57, 67.40, 90.29 and 60.31 ms in run order. Both enclosing references gave the same verdict for each case, so the matrix required one block. The [pair results](qualification/comparisons.csv) show normalized sync, delivery and resource guardrails. The [raw measurements](qualification/http.csv) include load and drain windows.

| Mean per role | Reference | Candidate |
| --- | ---: | ---: |
| Direct p99, ms | 1.392 | 1.375 |
| Sync p99, ms | 3.285 | 3.287 |
| Sync successes/s | 6,461.4 | 6,411.2 |
| Async accepted/s | 1,147.9 | 1,149.8 |
| Async CPU ms per acceptance | 1.996 | 2.000 |
| Async sampled peak RSS, MiB | 514.9 | 516.9 |
| Paced CPU ms per acceptance | 46.64 | 45.45 |
| Paced HTTP p95, ms | 20.44 | 14.46 |
| Burst CPU ms per acceptance | 1.600 | 1.622 |
| Burst sampled peak RSS, MiB | 455.0 | 452.7 |

All 282,182 measured asynchronous acceptances had one delivery each. All 800 scale-out messages were accepted without a scaling timeout. Of 6,940,083 [journaled exchanges](qualification/checks.csv), 6,940,082 returned HTTP/1.1 success headers. One cancelled GET to `/metrics` in B2 had an unknown outcome.

### Short profile with 4 KiB and 2 MiB

We also replayed the initial sizes with the matched sources. Steady cases ran three repetitions at concurrency 16, one second of warm-up and three seconds of load. Each role included three 100-message paced tests and three 1,000-message bursts, both at 4 KiB. This profile uses a different load history from the extended test.

| Pair | Block 1 | Block 2 |
| --- | --- | --- |
| A1 vs B2 | PASS | PASS |
| A1 vs B3 | PASS | FAIL, steady 4 KiB arrival p99 +10.14% and burst arrival p95 +10.24% |
| A4 vs B2 | FAIL, burst arrival p95 +18.24% | PASS |
| A4 vs B3 | FAIL, burst arrival p95 +11.76% | FAIL, steady 4 KiB arrival p99 +16.71% and burst HTTP p95 +20.95% |

The first block disagreed across references and triggered the repeat. Four of eight pairs failed. All normalized sync, paced, steady 2 MiB and resource checks passed. See the [192 raw results](qualification/short-http.csv), [pair verdicts](qualification/short-comparisons.csv) and [role checks](qualification/short-checks.csv).

All 116,225 measured async messages were delivered once, including 10,415 at 2 MiB. All 1,600 scaling messages were accepted without a timeout. All 2,724,967 journaled exchanges returned HTTP/1.1 success headers. The logs contain 9,474 internal file auto-pull warnings, 25 range pull warnings and a metadata read warning on the last reference. The earlier [file cleanup trace](lts-follow-up.md#raft-counters-and-internal-files) covered a different run. The cause of each warning here remains unverified.

### Measurement scope

Each serial block used fresh processes in the order reference A1, candidate B2, candidate B3, reference A4. The driver compared each candidate with both references using `--criteria non-regression`. The HTTP budgets were 10% for rates and tails, +20% CPU, +10% RSS and twice the Raft entries per accepted message. A contradictory case verdict against the two references triggers one complete repeat. All attempts count.

Raw values are per-role results. The sync comparator subtracts direct percentiles from gateway percentiles and divides gateway throughput by direct throughput. The direct control still incurs background gateway activity. CPU covers the three runtime processes per successful request or accepted message. Async includes drain. The sampled peak RSS is the highest simultaneous sum across those processes at about 500 ms intervals. Probes and consensus remain active throughout. The generator, function workers and supervisor are outside this sum. The [Local role file](qualification/admission.csv) reports separate load and resource windows. The queue cooldown experiment sampled about every half second during work and every second at idle.

## Kubernetes recovery

**Recovery checks passed within this scope. Log coverage is incomplete.** The isolated kind cluster running Kubernetes v1.37.0 ran one control plane, three workers and three anti-affined SlimFaas replicas. The Podman VM had 7 CPUs and 16 GiB. Generators, Jobs, functions and the independent receipt sink ran in the cluster. Each run used its own namespace and three retained volumes. The short run used normal probes. The separate 30 and 60 second run used the endurance profile to allow suspensions.

| [Operation accounting](qualification/kubernetes.csv) | Short run | Longer run |
| --- | ---: | ---: |
| Follower, leader and quorum suspensions | 1, 5, 10 s | 30, 60 s |
| Accepted operations | 303 | 705 |
| Unknown client outcomes | 2 | 111 |
| Confirmed missing among accepted | 0 | 0 |
| Verified async and stream IDs | 60 | 141 |
| Confirmed Jobs with receipts | 29 | 90 |
| Successful repeated ID and function pairs | 1 | 4 |
| Longest full recovery after resume | 4.81 s | 4.62 s |

All [15 suspensions](qualification/interruptions.csv) passed the harness checks. Each campaign also killed three runtime processes in succession and then restarted the entire StatefulSet on its original volumes. All 201 accepted async or stream IDs had successful receipts with matching length and SHA-256. No accepted Job repeated. The short campaign included both transfer modes, file checks up to 16 MiB, an intentionally interrupted upload verified absent, wake and cancellation, retries and dead-letter handling.

There were [113 uncertain client outcomes](qualification/unknowns.csv). The audit found 12 executed requests, one executed Job and eight writes present on all three nodes. Another 29 keys were absent at final observation and 63 operations remained unresolved. Of these 113, 97 arose during the two longer quorum interruptions. No minority probe returned success before restoration. Both longer probes timed out at the client and were present on all nodes at final inspection. The time of commitment cannot be inferred from that final observation.

The [five repeated ID and function pairs](qualification/repeats.csv) each had two successful receipts. Four were accepted async requests during crashes or the 60-second leader suspension. The fifth was a stream request with uncertain client acceptance during the 60-second quorum suspension. For example, the first duplicate during the crashes had the same queue ID and 64 KiB digest on attempts 0 and 1, nine seconds apart. A runtime kill fell between the first start and completion. This is consistent with [at-least-once delivery](../../async-functions.md). Use a durable application idempotency key before committing external side effects. These receipts cannot establish when acknowledgment became durable.

Each log audit retained nine runtime generations and found no observed prefix changes or managed OOM messages. Three earlier pod UIDs per campaign were no longer observable after the StatefulSet replacement. Both strict coverage audits failed. The complete fault windows contain 113 and 193 runtime error lines, mainly from the database service and history synchronization. These counts include deliberate outages. The full log intervals are retained separately from the healthy-path HTTP comparisons.

The standard container build stopped when Alpine could not resolve its package mirror. For this recovery test the .NET 11.0.101 SDK published a trimmed self-contained `linux-musl-arm64` build locally. An offline image reused Alpine 3.24.4 and test dependencies from `localhost/slimfaas-pr506:after-tools-net11-04`. The build removed the old app and tools, installed the new app and copied the current fixture and controller sources. All 186 published files passed SHA-256 verification inside the image. All four nodes loaded the same image ID. This qualifies only the tested recovery paths on this managed build. Production container validation and longer absences of 300 to 3,600 seconds remain open.

## Reproduction and retained evidence

The host used macOS 26.7.3, Apple silicon, 14 CPUs, 48 GiB and SDK 11.0.101. Local runtime binaries used Native AOT. The common .NET load driver ran without forensic logging outside the diagnostic. Use [the matched build procedure](lts-follow-up.md#build-identity-and-replay) at `3240246b`, then use the controller at `b80f3be2` for the HTTP matrices without rebuilding the measured binaries. The local reference can be recreated by applying only the dependency and diagnostic marker diff described there to `bfa2de56`. Local commit metadata may change its ID.

| Input | SHA-256 |
| --- | --- |
| Native reference | `5773c681d9400b69159fa9da254594bb3bc6cf8fff1f369eba85bef8b95dab23` |
| Native candidate | `1e13ceca698cd64a3cfb11f40a0ba6eb301f1018edb28892c0479de646e381f1` |
| SlimFaas.Benchmarks.dll | `c0e64062b3c1d424cc2852fece1890c91e972aaed885ca159374d7f31256771c` |
| Fibonacci.dll | `fb2a599d5c00a0e87633aad5b50deb4f3c5e18ed78939031199b65e06d0576b7` |
| HTTP workload controller | `f66fb6a7c4e172ecbc86070c81c11a2ac24ada2e64511afe1d34134f75efd85f` |
| Linux SlimFaas.dll | `2f0620c66389cc410c7981cf03c665804c02a7c2a740f3d5ef29c1c016cce796` |
| Test image ID | `6c9308685d9ce5bc22b66446388b4426e72feb81f9a2561ee37dd1664bbe0516` |
| Image archive | `8ccd565197fde3d22e614f0b99277ced69ec912a4b271335727136e34fe8eac1` |

For a fresh replay, stop after creating the matched `config.json` and use the following commands with the same `R` and `D` variables. Record both exit codes. A nonzero comparison can still produce a complete report.

```bash
jq '.workload_args += ["--async-paced-messages", "600"]' "$R/config.json" > "$R/p2-config.json"
jq '.workload_args = ["--duration", "3", "--warmup", "1", "--repetitions", "3",
    "--payload-bytes", "4096,2097152", "--concurrency", "16"]' "$R/config.json" > "$R/wide-config.json"
for profile in p2 wide; do
  status=0
  caffeinate -i python3 .bin/run-platform-matrix.py --blocks http \
    --config "$R/$profile-config.json" --output "$R/$profile" || status=$?
  echo "$profile exit $status"
  dotnet "$D" report --campaign "$R/$profile" --output "$R/$profile/publication.md"
done
```

For Local, repeat the [mixed procedure](lts-performance.md#mixed-traffic-and-managed-control) with the counts above and `--mode Local`. For memory, extend the [previous fixture](lts-follow-up.md) to ten rounds per series. Start fresh processes for the second series and remove both snapshot overrides. Record `vmmap -summary` per node after initial idle and cycles 3, 15 and 30. For the tuning experiment use `run-platform-workload.py --suite http` with 4 KiB, C16, two seconds, one second warm-up and two repetitions per role.

For the Linux build, use the same SDK and checkout. Preserve the controller sources at `b80f3be2` and the Alpine test dependencies as described above.

```bash
dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r linux-musl-arm64 --self-contained true \
  -p:PublishTrimmed=true -p:TrimMode=full -p:PublishAot=false -p:SkipClientAppBuild=true \
  -p:DebugType=none -p:DebugSymbols=false -p:SourceRevisionId="$(git rev-parse 3240246b)" \
  -o "$R/linux-stage/app"
```

For kind, follow the [cluster setup](../../benchmarking.md) using an isolated kubeconfig and a new namespace per run. Use `.bin/run-kubernetes-campaign.py` with `--suite chaos --roles follower,leader,quorum`. Supply `--probes normal --durations 1,5,10 --scenarios payloads,api,files,wake,retries,chaos,restarts` for the first run and `--probes endurance --durations 30,60 --scenarios api,chaos,restarts` for the second. Run `launch`, `wait`, `collect` and `stop` with the same explicit kubeconfig, namespace and controller output for each run. Verify quiescence before exporting and hashing the volumes.

The measurement host retains `artifacts/lts-398-p0-p2-20261228/`. The directories `mixed`, `mixed2`, `diagnostic`, `tuning`, `cycles`, `defaults`, `http` and `wide` contain offline reports. The `kube` directory retains controller records, image inputs and 1,516 verified files from the two volume exports. The combined SHA-256 index verified 38,808 files. The four dedicated kind nodes are stopped. Their original state remains on the VM. No campaign needs to resume.
