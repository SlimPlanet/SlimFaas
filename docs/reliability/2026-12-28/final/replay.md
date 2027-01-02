# Reproducing the December LTS measurements

Use the [report](../lts-final.md), [source trees and executable hashes](builds.csv), [tool hashes](tools.csv), [controller verdicts](verdicts.csv) and [arguments and manifest digests](evidence.csv) together. The original host retained the raw evidence under `artifacts/lts-398-final-20261228`. The repository holds the synthetic measurements and hashes. The local raw archives include node state and request journals. Some inactive request journals use lossless Zstandard compression. To read one, stream it through `zstd -dc` and verify its original SHA-256 against the retained index. Never write into a retained campaign.

## HTTP matrices

Use the repository root, an idle macOS arm64 host with SDK 11.0.101 and Python 3.11 or newer. Follow the [benchmark guide](../../../benchmarking.md) for ports, storage, journal retention and exclusivity. Keep generators, application builds, other benchmarks, export and cleanup outside each timed interval. Start with a new output directory. Set `W` to its absolute path.

```bash
mkdir -p artifacts
export P="$PWD/docs/reliability/2026-12-28/final/replay"
export W="$(mktemp -d "$PWD/artifacts/lts-replay.XXXXXXXX")"
touch "$W/.keep"
bash "$P/prepare.sh" driver ref base fast fair batch coord pace push nopace final stable
export D="$W/driver/SlimFaas.Benchmarks.dll"
"$W/final/SlimFaas" local validate -f "$PWD/slimfaas.local.yaml"
bash "$P/matrix.sh" p0
```

`prepare.sh` extracts Git archives and builds the runtime revisions separately. The aligned local ref uses `bfa2de56` and the two-file [alignment](replay/alignment.diff). The discarded coordinator experiment applies [the tested timing change](replay/coalescing.diff) to the batch build. The pace and push experiments apply only the corresponding runtime files to the same batch build. The nopace variant takes D and restores the two pre-optimization gateway files. Local experimental commit objects include test changes and may be absent from a clone. Their sources for the measured runtime are reconstructed by the script. File hashes in the record describe the actual run. A new compile can embed different paths or build metadata. Use one frozen driver and record the new hashes.

The wrapper reads the exact workload arguments from [evidence.csv](evidence.csv). It starts the macOS observer beside `.bin/run-platform-matrix.py`, preserves the matrix exit code and runs `report --campaign` and the window export after the controller exits. Exit code 1 means a failed gate. Inspect `matrix.json` and the role logs before continuing. Use a single invocation per name. The ordering below lists the remaining runs. Run each line separately and preserve failures.

```bash
bash "$P/matrix.sh" fair-iso
bash "$P/matrix.sh" batch-iso
bash "$P/matrix.sh" coord-iso
bash "$P/matrix.sh" pace-iso
bash "$P/matrix.sh" push-iso
bash "$P/matrix.sh" short-fast
bash "$P/matrix.sh" extended-fast
bash "$P/matrix.sh" extended-ref
bash "$P/matrix.sh" short-stable
bash "$P/matrix.sh" wide
bash "$P/matrix.sh" big
bash "$P/matrix.sh" confirm64
bash "$P/matrix.sh" confirm32
bash "$P/matrix.sh" short-nopace
bash "$P/matrix.sh" replay-fast
bash "$P/matrix.sh" replay-stable
```

The historical p0, extended-fast and extended-ref arguments are `--duration 60 --warmup 5 --repetitions 1 --payload-bytes 4096 --concurrency 16 --async-paced-messages 600`. The short and replay profiles use `--duration 3 --warmup 1 --repetitions 3 --payload-bytes 4096,2097152 --concurrency 16`. The focused burst always uses 1,000 messages of 4 KiB at concurrency 64. The short paced set has 100 messages. Wide and big vary the steady profile. The confirmation runs use 12 s, 3 s warm-up and 300 paced messages.

To reproduce the same-binary controls for a completed matrix, call the same controller comparison function. Use a fresh destination for each comparison.

```bash
python3 - "$W/extended-fast" <<'PY'
import json, runpy, sys
from pathlib import Path
folder = Path(sys.argv[1])
compare = runpy.run_path(".bin/run-platform-matrix.py")["compare_http"]
cfg = json.loads((folder / "config.json").read_text())
for block in sorted(folder.glob("http-attempt-*")):
    for first, last in [("1-before", "4-before"), ("2-after", "3-after")]:
        a, b = [block / r / "workload" for r in (first, last)]
        hashes = [json.loads((d / "parameters.json").read_text())["runtime_sha256"] for d in (a, b)]
        assert hashes[0] == hashes[1]
        output = folder.parent / f"{folder.name}-{block.name}-{first}-control"
        print(compare(cfg, a, b, output)["verdict"])
PY
```

The [window exporter](replay/windows.py) joins the nearest macOS observations and node metrics to each resource window. The [observer](replay/host.py) samples Mach CPU ticks, CPU time for campaign processes, pressure, swap, thermal warnings and disk counters. Process rates are CPU seconds per second. A brief burst can be shorter than the interval. Use driver resource evidence for acceptance.

## Microbenchmarks and cold pools

For developer runs, the two BenchmarkDotNet classes are available through the normal driver. The measured lock instrumentation is a separate managed probe. It temporarily adds counters in extracted sources. Its first handler blocks until all queued requests are present, including equal deadlines on a fixed clock. There are two warmups and seven observations per invocation. Run `micro.sh` with a fresh `W`. It uses the repeated steady JIT order. For the exploratory run, omit `DOTNET_TieredCompilation=0` and use `original batch batch original direct builder share share builder direct`. The original probe order for the steady series is in the script.

```bash
dotnet run -c Release --project benchmarks/SlimFaas.Benchmarks -p:SkipClientAppBuild=true -- micro --filter '*DeadlineBenchmarks*' '*PushRunBenchmarks*'
W="$(mktemp -d "$PWD/artifacts/lts-probe.XXXXXXXX")" bash "$P/micro.sh"
```

For the separate connection diagnostic, use the unmodified `driver` directory for acceptance. Instrument only the extracted source after copying the frozen binaries. Each measured request records its position immediately before sending. `POOL` lines give repetition, destination port, preheat flag, reuse index, connections before load and connections opened during load.

```bash
(
  cd "$W/source-driver"
  python3 "$P/burst-diag.py"
  dotnet build benchmarks/SlimFaas.Benchmarks -c Release -p:SkipClientAppBuild=true
)
diag="$W/source-driver/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0/SlimFaas.Benchmarks.dll"
i=0
for role in fast final final fast; do
  i=$((i + 1))
  variant=before
  if test "$role" = final; then variant=after; fi
  python3 .bin/run-platform-workload.py --suite http --runtime "$W/$role/SlimFaas" \
    --benchmark "$diag" --memorylab "$W/memory/SlimFaas.MemoryLab.dll" \
    --source-commit "$(cat "$W/$role.commit")" --variant "$variant" --ordinal "$i" \
    --duration 1 --warmup 1 --repetitions 1 --payload-bytes 4096 --concurrency 16 \
    --async-paced-messages 600 --output "$W/pools/$i-$role"
done
```

## Admission, memory and recovery

Build the worker before starting a measurement. The admission fixture drives the repository's `admission --scenario mixed` command. It writes one directory per role. Metrics uses Local sync plus `Async.UseMetrics`. Export each policy as a separate experiment, preserving the original parameters and all repetitions to disambiguate both Local rows. The memory fixture reuses the backlog harness with the default snapshot cadence. It waits for the full three-node depth before release and observes 60 seconds of idle time after each drain.

```bash
dotnet publish samples/Fibonacci -c Release -p:PublishAot=false -p:PublishTrimmed=false --self-contained false -o "$W/worker"
R="$W" python3 "$P/admit.py" mixed Default Local Strict Metrics
R="$W" python3 "$P/admit.py" mixed-recheck Metrics
R="$W" python3 "$P/depths.py" depths
python3 .bin/test-slimdata-local-chaos.py --runtime "$W/final/SlimFaas" \
  --source-commit "$(cat "$W/final.commit")" --output "$W/chaos" \
  --roles follower,leader,quorum --durations 1,5,10 \
  --scenarios payloads,api,files,wake,retries,chaos,restarts
```

Use the candidate source for the production image. Podman built the repository Dockerfile from its root with `--platform linux/arm64 --build-arg TARGETARCH=arm64 --build-arg TARGETPLATFORM=linux/arm64 --build-arg SOURCE_REVISION_ID=9e577094656d9953d6d559610287037b9206afd5`. The first attempt failed during Alpine DNS resolution. The successful build supplied `--add-host` for the Alpine, npm and NuGet hosts using addresses resolved in the Podman VM. Keep TLS verification enabled. The successful image digest was `sha256:628a08f764c007d9165e07da4e823d198132b78e7c3dcc983f221bf6db1d16a2`. The tools image digest was `sha256:e78abaf123982990dbe80e9bf85db5ea763cb5a3662c14d7b0ede917492d3401`.

For Linux memory, use the production `/app` files in the tools container with Python, the repository fixtures and a Release self-contained `linux-musl-arm64` driver. Run `depths.py linux-depths` from the repository root with `R=/evidence`, `D=/driver/SlimFaas.Benchmarks` and `RUNTIME=/app/SlimFaas`, a fresh writable evidence volume and `--memory=2g --memory-swap=2g`. This runs the three depths once.

For Kubernetes, use the [dedicated cluster procedure](../../../benchmarking.md) and a private kubeconfig. The test used kind nodes running Kubernetes v1.37.0 at `sha256:a1ed56cfb0e7b93589bdf97c8cd566405a265939e3620fc4f5de89adff580ae5`, one control plane and three workers. Load both images on each node. Run the following in two fresh, isolated namespaces using the controller's required prefix. Supply the production image as `--image` and the tools image as `--controller-image`. Repeat with `--probes endurance --durations 30,60 --scenarios api,chaos,restarts` in the second namespace.

```bash
common=(--kubeconfig "$KUBECONFIG" --namespace "$NS" --output "$W/kube/$NS")
python3 .bin/run-kubernetes-campaign.py launch "${common[@]}" --suite chaos \
  --image "$RUNTIME_IMAGE" --controller-image "$TOOLS_IMAGE" --source-commit "$(cat "$W/final.commit")" \
  --roles follower,leader,quorum --probes normal --durations 1,5,10 \
  --scenarios payloads,api,files,wake,retries,chaos,restarts
python3 .bin/run-kubernetes-campaign.py wait "${common[@]}" --timeout 3600
python3 .bin/run-kubernetes-campaign.py collect "${common[@]}"
```

Verify the namespace, pod UIDs, labels, containers and images against the saved inventory before running `stop` with the same arguments. Retain the volumes, verify the exported checksums, reconcile receipts with the client ledger, and inspect uncertain outcomes separately from confirmed deliveries. Keep failed attempts. After all writers stop, export and verify evidence before applying the [retention policy](../../../benchmarking.md#benchmark-and-evidence-retention).
