# SlimFaas LTS performance check, 28 December 2026

The [follow-up with matched builds](lts-follow-up.md) reports the longer 4 KiB
tests, the Raft sampling fix, the file cleanup trace and the Local and memory results.

**FAIL for HTTP non-regression.** The candidate from [PR #642](https://github.com/SlimPlanet/SlimFaas/pull/642) missed the 4 KiB synchronous p99 budget in five of six evaluable comparisons with [0.94.0](https://github.com/SlimPlanet/SlimFaas/releases/tag/0.94.0). Two more comparisons lacked valid Raft data. Every evaluable 2 MiB steady case passed. The [release performance issue](https://github.com/SlimPlanet/SlimFaas/issues/398) remains open.

The largest recurring difference is sensitive to the direct control. At 4 KiB the median raw gateway p99 across repetitions was 3.25 ms for the release and 3.27 ms for the candidate. A faster direct request can increase the measured overhead even when the gateway itself gets faster. The data support withholding LTS sign-off. They do not isolate a defect in the routing change.

## How to read the comparison

Each block starts and ends with the published release (A1 and A4). B2 and B3 are independent starts of the candidate. The same driver compares each B with both A runs using `compare --criteria non-regression`. The first block had inconsistent verdicts across references and triggered one complete repeat. All eight comparisons count. The [per-case decisions](comparisons.csv) include both blocks and the [run checks](checks.csv) identify each raw report by SHA-256.

| Block | A1 vs B2 | A1 vs B3 | A4 vs B2 | A4 vs B3 |
| --- | --- | --- | --- | --- |
| 1 | FAIL | FAIL | INCONCLUSIVE | INCONCLUSIVE |
| 2 | FAIL | FAIL | FAIL | PASS |

For steady sync the driver subtracts the direct percentile from the gateway percentile and divides gateway throughput by direct throughput. It compares p95, p99 and this rate ratio at a 10% limit. Each percentile is the median of three per-run percentiles. Rates in the ratio are arithmetic means. Here are the raw inputs for the repeated 4 KiB failure.

| Block | Run | Gateway req/s | Direct p99 ms | Gateway p99 ms | Added p99 ms |
| --- | --- | ---: | ---: | ---: | ---: |
| 1 | A1 | 6,513.7 | 4.314 | 3.771 | −0.543 |
| 1 | B2 | 6,491.1 | 1.466 | 3.809 | 2.343 |
| 1 | B3 | 6,470.0 | 1.478 | 3.186 | 1.708 |
| 1 | A4 | 6,480.1 | 1.523 | 3.268 | 1.745 |
| 2 | A1 | 6,471.1 | 1.622 | 3.228 | 1.607 |
| 2 | B2 | 6,450.5 | 1.380 | 3.305 | 1.925 |
| 2 | B3 | 6,521.2 | 1.434 | 3.208 | 1.774 |
| 2 | A4 | 6,485.6 | 1.518 | 3.168 | 1.651 |

In block 1 the direct p99 exceeded the gateway p99 on A1. These samples come from separate windows. The [comparer](../../../benchmarks/SlimFaas.Benchmarks/Application/BenchmarkComparer.cs) records +100% when an added latency increases from a nonpositive reference. The +100% flag in those two rows cannot be interpreted as a doubling of gateway latency. In block 2, B2 exceeded the added p99 limit against both references (+19.82% and +16.64%). B3 crossed the limit against A1 (+10.43%) and stayed within it against A4 (+7.50%).

### Async and scaling

Steady async checks use acceptance throughput and p99 for both HTTP and arrival at the function. Paced and burst checks use throughput and both p95 values. The limits are 10% for latency and throughput, +20% for CPU per accepted message, +10% for peak RSS and twice the Raft entries per accepted message. The `async-resources` verdict includes the focused resource checks. Its numeric columns describe the steady matrix.

- In block 1, B2 vs A1 missed the 4 KiB HTTP p99 limit (+10.95%). Burst arrival p95 rose 14.58%. Paced HTTP and arrival p95 rose 25.84% and 13.68%. Paced median peak RSS was 527.67 MiB on A1, 582.44 on B2 (+10.38%) and 587.58 on B3 (+11.35%).
- A4 in block 1 recorded zero Raft entries on the first 1,000-message burst. The cluster counter stayed at 3,027 through the final diagnostics sample despite refreshed CPU readings. Both comparisons using this reference are inconclusive. The [raw repetitions](http.csv) retain the zero.
- In block 2 all resource checks passed. B2 vs A4 missed the paced HTTP p95 (+16.40%) and burst arrival p95 (+10.53%) limits.
- Each run accepted 200 scaling messages at concurrency 32. The candidate reached four ready replicas in 5.26–8.46 s and drained in 18.29–21.17 s. The release took 5.25–8.33 s and 18.22–21.20 s respectively. No scaling timeouts occurred. The comparator checks completion and errors without a relative scale-out latency limit.

### Capacity and integrity

The following values describe the 12 repetitions per build and case across the two blocks. Rates, CPU and p99 are medians. Peak memory is the largest sampled sum across all three gateway processes. Each cell gives **release → candidate**. The [192 measurement rows](http.csv) also report latency at the receiver and the drain window.

| Case | Requests or accepts/s | Delivered/s incl. drain | HTTP p99 ms | CPU ms/op | Peak MiB |
| --- | ---: | ---: | ---: | ---: | ---: |
| Sync 4 KiB | 6,474.5 → 6,473.5 | — | 3.25 → 3.27 | 0.532 → 0.532 | 520.7 → 518.2 |
| Sync 2 MiB | 190.8 → 190.2 | — | 90.30 → 90.83 | 13.66 → 13.65 | 534.0 → 516.8 |
| Async 4 KiB | 1,135.0 → 1,136.8 | 784.1 → 803.3 | 24.86 → 22.71 | 2.12 → 2.12 | 536.2 → 545.6 |
| Async 2 MiB | 143.6 → 141.6 | 101.2 → 100.5 | 185.04 → 189.62 | 54.49 → 53.93 | 519.1 → 525.9 |
| Paced 4 KiB | 8.85 → 8.93 | 8.03 → 8.05 | 21.18 → 19.05 | 49.74 → 49.85 | 593.9 → 636.6 |
| Burst 4 KiB | 2,367.2 → 2,295.6 | 643.6 → 649.6 | 50.66 → 45.22 | 1.61 → 1.56 | 607.6 → 636.3 |

The candidate completed 240,453 synchronous proxy calls and accepted 59,344 measured asynchronous messages across steady, paced and burst traffic. The target recorded no missing or duplicate deliveries on either build. Scaling and warm-ups are counted separately. Of 2,737,424 journaled exchanges including warm-up, probes and controls, two had unknown outcomes. Both were cancelled `GET /metrics` reads on block 2 A1. All other recorded response headers were HTTP/1.1 and 2xx.

Supervisor logs contained 4,775 internal file auto-pull warnings on the release and 4,943 on the candidate. Range pulls also warned 10 and 15 times respectively. Counts describe log entries. They do not identify distinct failed business operations. The run did not audit complete log coverage or prove recovery of offloaded payloads after a crash.

## Mixed traffic on three gateways and three workers

**OBSERVED** for the [admission cases in #594](https://github.com/SlimPlanet/SlimFaas/issues/594). The following comparison isolates the PR against its base on `main`. Each mode ran in its own A1, B2, B3, A4 sequence. Rates and per-run percentiles below are the means of the two runs per version. TTFB covers the two streaming routes. The [12 individual runs](admission.csv) include resource windows, wait histogram bounds, per-worker delivery ranges and report hashes.

| Mode | Requests/s main → PR | p99 ms main → PR | Streaming TTFB p99 ms main → PR | CPU ms/request main → PR | Mean peak MiB main → PR |
| --- | ---: | ---: | ---: | ---: | ---: |
| Default | 889.9 → 889.8 | 66.9 → 68.6 | 20.2 → 22.6 | 2.23 → 2.21 | 396.6 → 395.1 |
| Local | 711.1 → 668.0 | 221.3 → 248.2 | 244.6 → 211.2 | 2.27 → 2.26 | 428.7 → 420.8 |
| Strict | 293.7 → 284.0 | 835.5 → 839.3 | 887.9 → 855.7 | 4.23 → 4.26 | 393.6 → 398.5 |

Local had the widest candidate throughput range, 601.6–734.4 requests/s against 703.3–718.8 on main. That spread warrants longer runs before attributing the difference to the PR. No release budget is defined for this mix.

All 48,000 measured requests succeeded. Each of the 12,000 HTTP 202 responses matched one start and one completion at the worker by request ID, queue element ID, function, length and SHA-256. The check excluded warm-up receipts. All three workers handled messages in every run. Stream checks included the final event markers.

## Managed routing control

The [BenchmarkDotNet results](micro.csv) cover one operation, `HttpHotPathBenchmarks.ProxyAcquireReleaseSync`, compiled separately on main and the candidate. Mean elapsed times in A1, B2, B3, A4 order were 195.2, 191.9, 186.5 and 185.8 ns. All four runs allocated 192 bytes per operation. This short in-process JIT control exercises IP acquisition and release on a static inventory. It cannot measure Native AOT memory or the distributed admission path.

## Environment and replay

The host was an Apple M4 Pro with 14 logical CPUs, 48 GiB RAM and macOS 26.7.3 arm64. Measurements ran sequentially on a shared workstation. No concurrent builds or other benchmark campaigns were started. OS update and endpoint protection processes were active on the host. Timing used one machine and its UTC clock without an external accuracy check.

| Input | Commit | SHA-256 of executable or assembly |
| --- | --- | --- |
| A for HTTP, published Native AOT 0.94.0 | [cb4ccc84](https://github.com/SlimPlanet/SlimFaas/commit/cb4ccc84842293b910dd1c1a34a053b2a7247df5) | `65729c3b06641b576ed36406ba7a3c49c49db162a61233c2a3ea2c593692b09f` |
| A for mixed traffic, Native AOT main | [bfa2de56](https://github.com/SlimPlanet/SlimFaas/commit/bfa2de56261d5f04fe8eb426d6f74da61f47dad8) | `38df77707e936c4e238da641341a39830b364c3681aa2d7c818367d225b08c2a` |
| B for both, Native AOT PR #642 | [07d20cb8](https://github.com/SlimPlanet/SlimFaas/commit/07d20cb803a6085388f9f126c5e01a1af7c26dc4) | `75c1346b7d84337b1dd234e6059d3487ea02e253a69d7c9a83b4100d61f648ca` |
| Common .NET 11.0.1 driver and target | 07d20cb8 | `60b36b681c10c7a0f83483377a74d423c192cf8fe11efca456cc22d856b8793f` |
| Managed Fibonacci worker | 07d20cb8 | `4c06d22a3fe9edecaf6ee6a5e66603b4ba4771a2378ef3a8650bcd6d991441c5` |
| Python 3.14.4 matrix | 07d20cb8 | `c7378ad4a69acb1083ae1e75cc9e35d79a57d9f1a23653f16b500210642bcad9` |
| Python workload controller | 07d20cb8 | `78200a5cba7ec9911276ed8d2daad250d7b5c591312e277b9ea86bff2e74ff18` |

Restoring tag 0.94.0 from source failed with NU1903 for YamlDotNet 18.1.1. The audit stayed enabled. HTTP used the published macOS executable after verifying the ZIP against the GitHub asset digest and release checksums. The candidate uses YamlDotNet 18.1.2. These build and dependency differences limit attribution. The mixed comparison instead uses the base commit of #642 and the same SDK 11.0.101 on both sides. Local publishes completed with MemoryPack.Core and System.Configuration.ConfigurationManager trim/AOT warnings and Apple command line tool diagnostics.

### HTTP

Use a clean checkout of `07d20cb8` with the .NET 11.0.101 SDK, macOS command line tools, GitHub CLI and Python 3.14. Run from the repository root with a fresh output directory and at least 20 GiB of free space plus room for journals and data.

```bash
set -eu
export R="$PWD/artifacts/lts-398-replay"
export D="$PWD/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll"
mkdir "$R"
gh release download 0.94.0 --repo SlimPlanet/SlimFaas -D "$R" -p SlimFaas-osx-arm64.zip
(
  cd "$R"
  echo 'de2763a7139e789df1a66ca1d445465d7ce8d79a765444b9455d736de7d8e833  SlimFaas-osx-arm64.zip' | shasum -a 256 -c -
  unzip -q SlimFaas-osx-arm64.zip -d release
)
git worktree add --detach "$R/refsrc" bfa2de56
(cd "$R/refsrc" && dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 -p:SkipClientAppBuild=true -o "$R/before")
dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 -p:SkipClientAppBuild=true -o "$R/after"
dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true
dotnet build tools/SlimFaas.MemoryLab -c Release -p:SkipClientAppBuild=true
dotnet publish samples/Fibonacci -c Release -p:PublishAot=false -p:PublishTrimmed=false --self-contained false -o "$R/worker"
cat > "$R/config.json" <<EOF
{
  "environment": "macos",
  "before": "$R/release/SlimFaas",
  "after": "$R/after/SlimFaas",
  "before_commit": "cb4ccc84842293b910dd1c1a34a053b2a7247df5",
  "after_commit": "07d20cb803a6085388f9f126c5e01a1af7c26dc4",
  "benchmark": "$D",
  "memorylab": "$PWD/tools/SlimFaas.MemoryLab/bin/Release/net11.0/SlimFaas.MemoryLab.dll",
  "compare_command": ["dotnet", "$D"],
  "workload_args": ["--duration", "3", "--warmup", "1", "--repetitions", "3",
                    "--payload-bytes", "4096,2097152", "--concurrency", "16"]
}
EOF
python3 .bin/run-platform-matrix.py --config "$R/config.json" --blocks http --output "$R/http"
```

A nonzero comparison exit is expected when a budget fails. Once the writers exit, export the evidence separately.

```bash
dotnet "$D" report --campaign "$R/http" --output "$R/http/publication.md"
```

Each run uses three fresh persistent SlimFaas Local nodes. The driver alternates direct and sync order, then measures async. After the steady matrix it runs three repetitions of a paced series of 100 messages at a 100 ms interval and a 1,000-message burst at concurrency 64. The async drain timeout is 180 s. HTTP journaling was enabled throughout.

CPU is gateway CPU time per successful request or accepted message. The sampler sums the three live working sets at the boundaries and about every 500 ms. Shorter spikes can be missed. Sync covers load. Async and mixed resources include drain, background consensus and probes. The final Raft refresh is outside the CPU window. Direct rows reflect background gateway work. Generator, worker and supervisor resources are excluded.

### Mixed traffic and managed control

For each of Default, Local and Strict, run main, candidate, candidate and main in that order. Use a fresh directory per run. Generate the one-function [activity fixture](../../../.bin/run-activity-comparison.py) with the common published worker. The following example sets up B2 in Local mode. Set `mode`, `role`, `rep` and `build` for each run. Each build has repetitions 1 and 2 within each mode.

```bash
export mode=Local role=2-after rep=1
export build=07d20cb803a6085388f9f126c5e01a1af7c26dc4
export run="$R/mixed/$mode-$role"
mkdir -p "$R/mixed"
echo '{"arguments":{"repetitions":2}}' > "$R/mixed/parameters.json"
python3 - <<'PY'
import json, os, runpy
from pathlib import Path
fixture = runpy.run_path('.bin/run-activity-comparison.py')
run = Path(os.environ['run'])
run.mkdir()
worker = Path(os.environ['R']) / 'worker/Fibonacci.dll'
(run / 'base.yaml').write_text(fixture['manifest'](worker, run, 1))
settings = {
    'SlimFaas/MinIdleReplicas': '3', 'SlimFaas/MinActiveReplicas': '3',
    'SlimFaas/NumberParallelRequest': '30', 'SlimFaas/NumberParallelRequestPerPod': '10',
    'prometheus.io/path': '/metrics', 'prometheus.io/port': '{port}', 'prometheus.io/scrape': 'true'
}
mode = os.environ['mode']
if mode != 'Default':
    settings['SlimFaas/Admission'] = json.dumps({
        'Shared': {'MaxConcurrencyQuery': 'max(application_max_concurrency)',
                   'Rules': [{'Query': 'max(worker_queue_depth)', 'StopAt': 7, 'ResumeAt': 1}],
                   'ScrapeMs': {'Idle': 5000, 'Active': 1000, 'Pressure': 250}},
        'Sync': {'Mode': mode, 'MaxPendingPerGateway': 512, 'MaxWaitSeconds': 120},
        'Async': {'UseMetrics': False}
    })
overlay = {'functions': {'fibonacci2': {'annotations': settings}}}
(run / 'replicas.yaml').write_text(fixture['CHAOS']['manifest_yaml'](overlay))
PY
"$R/${role#*-}/SlimFaas" local up -f "$run/base.yaml" -f "$run/replicas.yaml"
```

With the same exported variables in another shell, wait for three workers on each gateway via `/status-function/fibonacci2`. Warm the gateways before running the [admission driver](../../benchmarking.md#per-pod-admission).

```bash
for port in 30121 30122 30123
do
  curl -fsS "http://127.0.0.1:$port/function/fibonacci2/hello/admission"
done
dotnet "$D" admission --scenario mixed --mode "$mode" --build "$build" --repetition "$rep" \
  --node-urls http://127.0.0.1:30121,http://127.0.0.1:30122,http://127.0.0.1:30123 \
  --concurrency 32 --distribution balanced --stream-delay-ms 50 \
  --warmup-messages 400 --messages 4000 --receipts "$run/receipts" --output "$run"
```

Stop the supervisor and wait for its processes to exit between runs. Each measured phase has 1,000 requests each for ordinary HTTP, SSE, chat streaming and durable async submission. Throughput counts successful responses, including HTTP 202. The worker advertises seven slots. Default omits the admission annotation. The two other modes use the queue-depth rule without the demo autoscaler. Export the completed set with `dotnet "$D" report --campaign "$R/mixed" --output "$R/mixed/publication.md"`.

For the managed control build the same Release benchmark project in `$R/refsrc` before timing. Use the driver from each respective build and a fresh output directory for each run.

```bash
(cd "$R/refsrc" && dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true)
for role in 1-before 2-after 3-after 4-before
do
  driver="$D"
  if [[ "$role" == *-before ]]
  then
    driver="$R/refsrc/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll"
  fi
  dotnet "$driver" micro --filter '*HttpHotPathBenchmarks.ProxyAcquireReleaseSync*' \
    --exporters json --artifacts "$R/micro/$role"
done
```

The main and candidate managed benchmark assemblies had SHA-256 `c89f1878949935b2fef83acfaf89da4b03c45306d10f60d1f9473404965f9009` and `60b36b681c10c7a0f83483377a74d423c192cf8fe11efca456cc22d856b8793f` respectively.

## Evidence and remaining work

The measurement host retains `artifacts/lts-398-20261228/` with the HTTP and mixed `publication.{json,csv,md}` exports, `http/matrix.json`, individual comparisons, BenchmarkDotNet reports under `micro/`, request journals, receipts, logs, manifests, checksums and persistent state. Only the reviewed tables and hashes are in Git. The eight HTTP runs and twelve mixed runs have finished. A replay needs fresh directories.

Before an LTS decision, repeat the 4 KiB control over longer windows with matched builds on an isolated host, investigate the missing burst counter and correlate file warnings with offload cleanup. This check covers a subset of [#398](https://github.com/SlimPlanet/SlimFaas/issues/398) and [#594](https://github.com/SlimPlanet/SlimFaas/issues/594). It does not install a CI gate or qualify high-connection-count streaming, Kubernetes, failure recovery or endurance.
