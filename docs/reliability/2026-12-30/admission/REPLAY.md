# Replaying the 30–31 December runs

Use Bash at the repository root, an idle test Mac with a running disposable
Podman machine, .NET SDK 11.0.101 and Python 3.14.4. The watchdog samples
the VM even in native runs. The [build manifest](builds.csv) records the
exact runtime, benchmark and probe binaries. The initial branch SHA was
`78a23b2b0a931c1ed54bc29626f547c0485067d2`. Use the scripts from the
report revision with the archived sources below. Keep all output outside
tracked files. Run one command at a time with a new output and storage root.
Never resume a role that tripped the guard.

## Preparation and evidence

[Platform preparation](../lts-platform.md#reproduction) describes the
`guard`, `official`, `memory`, `sweep`, `meter` and Linux builds.
Reuse its image IDs and containerd digests only after verifying them.
The [Linux setup](../lts-platform.md#recreate-the-instrumented-linux-runs)
uses the same tools and diagnostic images. Prepare those files under
`$W` before the matrix. Use the benchmark's normal worker build.
Clear inherited SlimFaas and SlimData overrides before each experiment.
Use clean archives for all overlays.

```bash
set -eu -o pipefail
export W="$PWD/artifacts/admission-$(date -u +%Y%m%d%H%M%S)"
export H="$PWD/docs/reliability/2026-12-30"
export Q="$H/platform" T="$H/admission"
export G=4e63871b67436d5210a934504bccc9d8abf838a1
export F=dfd0bfd1241343470de548369a0b74dbb50531df
export R=74abd232f5aa422562d5b608a43956b3934b316c
mkdir "$W"
touch "$W/.keep"
python3 -B "$T/test_admission.py"
for item in intake2:$G times:$G product:$F gates:$F ready:00cd437e2390a7275bd66c32ac43bcee1438db25 resumed:$R; do
  name=${item%:*}
  sha=${item#*:}
  dir="$W/src-$name"
  mkdir "$dir"
  git archive "$sha" src/SlimData src/SlimFaas Directory.Build.props Directory.Build.targets \
    Directory.Packages.props .editorconfig global.json eng benchmarks/Common \
    benchmarks/SlimFaas.Benchmarks client/dotnet/SlimFaasClient/src | tar -xf - -C "$dir"
  echo "$sha" > "$W/$name.commit"
  if [ "$name" = intake2 ]; then
    python3 -B "$T/driver.py" "$dir"
    dotnet build "$dir/benchmarks/SlimFaas.Benchmarks" -c Release \
      -p:SkipClientAppBuild=true -p:SourceRevisionId="$sha"
    cp -R "$dir/benchmarks/SlimFaas.Benchmarks/bin/Release/net11.0" "$W/$name"
  else
    case "$name" in times|gates) python3 -B "$T/instrument.py" "$dir" ;; esac
    dotnet publish "$dir/src/SlimFaas/SlimFaas.csproj" -c Release -r osx-arm64 \
      -p:DebugType=none -p:DebugSymbols=false -p:SkipClientAppBuild=true \
      -p:SourceRevisionId="$sha" -o "$W/$name"
  fi
done
```

`watch.py` runs outside the generator. Host free space is the lower of
the workspace and output mounts, sampled every 0.5 s. Local state shared
that mount here. The VM sampler checks root, the evidence mount and named
volume paths every second. A stale VM reading over five seconds, deadline
or free space below 20 GiB plus reserve marks `INCOMPLETE` and stops new
work. Allow at least 4 GiB extra for Mac roles and 5 GiB for Linux matrices
including export. Bounded diagnostics used 3–4 GiB. Increase these margins
for larger WAL, snapshot generations, spill copies or longer exports.
Allow up to 20 s before stopping the local supervisor, 25 s before forcing
a remote stop and 65 s before controller teardown. Verify shutdown separately.

Preserve each plan, heartbeat, exit status, workload status, shutdown report,
raw data and checksums. No artifact maintenance ran during timing. Product
cleanup remained enabled. After shutdown the wrappers can compress verified
new spill copies using APFS or Zstandard. Restore any `.zst` file into a
separate forensic copy and check `spill.sha256` before replay. Local raw
evidence remains under `artifacts/lts-398-admission-20261230` on the test
host. Use `python3 .bin/prune-benchmarks.py --days 30` for a dry run.
The campaign applied pruning only with an empty selection.

## Official campaigns

Each row requires a fresh root on both sides. Use the Linux image ID file
and the private kind setup below for their respective rows. Monitor with
`iostat -d -w 2` and `python3 -B docs/reliability/2026-12-29/account/host_usage.py "$W"`
in separate terminals, saving the latter to `$W/<name>-host.jsonl`. Stop
samplers after the campaign. Preserve nonzero results and inspect the
matrix before starting another role.

```bash
run_matrix() {
  local name=$1 rc=0
  python3 -B "$Q/matrix.py" "$W" "$@" --no-journal
  sed -i '' "s/slimfaas-pr506-p30$name/slimfaas-pr506-a30$name/g" "$W/$name.json"
  caffeinate -i python3 -B "$T/guarded.py" --config "$W/$name.json" \
    --blocks http --output "$W/$name" || rc=$?
  echo "$rc" > "$W/$name.exit"
  test -s "$W/$name/matrix.json" || return 2
  dotnet "$W/official/SlimFaas.Benchmarks.dll" report --campaign "$W/$name" \
    --output "$W/$name/publication.md"
  python3 -B "$Q/controls.py" "$W/$name"
}
run_matrix macab macos 16 64 --sizes 2097152 --clients 1,16
run_matrix macba macos 64 16 --sizes 2097152 --clients 1,16
run_matrix pab podman 16 64 --sizes 2097152 --clients 1,16
run_matrix pba podman 64 16 --sizes 2097152 --clients 1,16
run_matrix kab kubernetes 16 64 --sizes 2097152 --clients 1,16
run_matrix kba kubernetes 64 16 --sizes 2097152 --clients 1,16
```

For the second series use a separate `$W/post` as `W` inside a subshell.
Point its `guard` and `guard.commit` at `product` and `product.commit`
and link the common official driver, MemoryLab, sweep driver and worker.

```bash
run_matrix longretry macos 16 64 --duration 60 --paced 600
run_matrix wide64 macos 16 64 --clients 1,32,64,128
run_matrix large64 macos 16 64 --sizes 2097152 --clients 1,16
python3 -B "$Q/fixtures.py" "$W" --candidate 64
for role in ref final; do cp "$W/guard.commit" "$W/$role.commit"; done
R="$W" D="$W/official/SlimFaas.Benchmarks.dll" \
  python3 -B "$T/watch.py" "$W/watch-admit64" --seconds 10000 -- \
  python3 -B "$T/isolate.py" "$W/admit64" python3 -B "$W/admit.py" \
  admit64 Default Local Strict Metrics
```

## Controlled offers and recovery

Back in the original `W`, set only the indicated variables. Each plan entry
is bytes, messages/s, seconds, maximum HTTP senders and optional flags.
The first stage starts on a newly ready cluster. There is no discarded
warmup in this diagnostic. Later stages share the drained, warm cluster.
The official matrix warms for 3 s (5 s for the 60 s profile).

```bash
plan='4096/60/4/16/varied,2097152/6/4/1/varied,2097152/6/4/4/varied,2097152/6/4/16/varied,4096/100/18/16/varied/split/pause,2097152/8/16/16/varied/pause,4096/120/16/16/varied/mixed/pause'
queue=(SlimFaas__AsyncAdmission__MaxQueueMessages=160 SlimFaas__AsyncAdmission__MaxQueueBytes=786432)
files=(SlimFaas__AsyncAdmission__MaxFileBytes=33554432 SlimFaas__AsyncAdmission__MinFreeDiskBytes=21474836480)
export INTAKE_RESERVE=3
measure_intake() { bash "$T/diagnose.sh" "$@"; }
measure_intake raw2 times "$plan"
for pair in off:gates fixedoff:resumed; do
  binary=${pair#*:}
  prefix=${pair%off:*}
  measure_intake "${prefix}off" "$binary" "$plan"
  env "${queue[@]}" bash "$T/diagnose.sh" "${prefix}q" "$binary" "$plan"
  env "${files[@]}" bash "$T/diagnose.sh" "${prefix}f" "$binary" "$plan"
  env "${queue[@]}" "${files[@]}" bash "$T/diagnose.sh" "${prefix}both" "$binary" "$plan"
done
for size in 64 32; do
  env "${queue[@]}" "${files[@]}" bash "$T/diagnose.sh" "fixed$size" resumed "$plan" \
    --wal-chunk-bytes "$((size*1024))"
done
edge='4096/10/3/1/varied,1048575/5/3/1/varied,1048576/5/3/1/varied,1048577/5/3/1/varied,2097152/5/3/1/varied,1048576/5/3/1/stream/varied,1048577/5/3/1/stream/varied,2097152/5/3/1/stream/varied'
step='2097152/50/4/1/direct/varied,2097152/50/4/1/direct/varied/plain,2097152/20/5/1/varied,2097152/20/5/4/varied,2097152/20/5/16/varied,2097152/50/5/16/varied'
measure_intake edge times "$edge"
measure_intake alt times 1048576/5/3/1/varied --async-offload-threshold 524288
measure_intake step times "$step"
env "${files[@]}" bash "$T/diagnose.sh" stepf gates "$step"
env "${files[@]}" bash "$T/diagnose.sh" reject gates '2097152/5/3/1/stream/varied,4096/40/3/16/varied'
mkdir "$W/summary"
python3 -B "$T/intake.py" "$W/summary" "$W"/{raw2,off,q,f,both,fixedoff,fixedq,fixedf,fixedboth,fixed64,fixed32,edge,alt,step,stepf,reject}
```

For `edgeok` and fault tests use 8 MiB queue values and 768 MiB retained
Files. For `edgeb` repeat with 786432 queue bytes. Use fresh roots for
`copies.py` and `recover.py`. The latter takes **bytes**, with zero for native.

```bash
(
  export SlimFaas__AsyncAdmission__MaxQueueMessages=160 SlimFaas__AsyncAdmission__MaxQueueBytes=8388608
  export SlimFaas__AsyncAdmission__MaxFileBytes=805306368 SlimFaas__AsyncAdmission__MinFreeDiskBytes=21474836480
  measure_intake edgeok gates "$edge"
  SlimFaas__AsyncAdmission__MaxQueueBytes=786432 measure_intake edgeb gates "$edge"
  for copies in 0 1 2; do
    python3 -B "$T/watch.py" "$W/watch-readycheck$copies" --reserve 3 -- \
      python3 -B "$T/isolate.py" "$W/readycheck$copies" python3 -B "$T/copies.py" \
      "$W/readycheck$copies" "$W/ready/SlimFaas" "$copies"
  done
  for size in 16 64; do
    chunk=0
    if [ "$size" = 64 ]; then chunk=65536; fi
    root="$W/fixedr$size"
    python3 -B "$T/watch.py" "$W/watch-fixedr$size" --seconds 2700 --reserve 3 -- \
      python3 -B "$T/isolate.py" "$root" python3 -B "$T/recover.py" "$chunk" \
      --runtime "$W/resumed/SlimFaas" --output "$root" --source-commit "$R" \
      --scenarios payloads,chaos,restarts --payload-sizes 4096,1048576,1048577,2097152 \
      --durations 1,5 --roles follower,leader,quorum --concurrency 3
  done
)
```

For the earlier recovery series substitute `product` or `ready`, its commit,
and `payloads,files,retries,chaos,restarts`. The Linux partition harness used
`--network=none`, a nested `unshare --fork --kill-child=TERM --net`,
loopback up only inside it, `--scenarios payloads,partitions` and
`--payload-sizes 4096,2097152`. Never inject a fault in the host namespace.


## Endurance and kind

Use the uninstrumented `product` runtime and the diagnostic `sweep` driver
for macOS endurance. Set `SLIMFAAS_SWEEP` to `500x12,1000x12,1900x20`,
then `1900x600` and `1900x1800` in separate fresh runs. For journal controls
use `500x12,1900x12` with and without `--no-http-journal` in ABBA order.

```bash
name=short64
export SLIMFAAS_SWEEP=500x12,1000x12,1900x20
mkdir "$W/$name"
echo "$name mac 64 guard $SLIMFAAS_SWEEP" > "$W/$name/plan"
python3 -B "$T/watch.py" "$W/watch-$name" --seconds 7200 --reserve 4 -- \
  python3 -B "$T/isolate.py" "$W/$name" python3 .bin/run-platform-workload.py \
  --runtime "$W/product/SlimFaas" --output "$W/$name/workload" --source-commit "$F" \
  --benchmark "$W/sweep/SlimFaas.Benchmarks.dll" --memorylab "$W/memory/SlimFaas.MemoryLab.dll" \
  --suite http --duration 12 --warmup 0 --repetitions 1 --concurrency 256 \
  --variant before --ordinal 1 --payload-bytes 4096 --no-http-journal --wal-chunk-bytes 65536
unset SLIMFAAS_SWEEP
```

On Podman stage the production Linux publish of `$F` at `$vm/bin` in a
fresh VM folder. Use the diagnostic image ID from the platform build.
The output mount must be writable by UID 1000. Change the name and plan
together for each of the same three steps.

```bash
vm=/var/home/core/slimfaas-pr506/a30linux
name=pshort
container=slimfaas-pr506-a30$name
image=sha256:$(cut -d' ' -f1 "$W/diag-id")
export SLIMFAAS_SWEEP=500x12,1000x12,1900x20
mkdir "$W/$name"
echo "$name linux 64 guard $SLIMFAAS_SWEEP" > "$W/$name/plan"
podman machine ssh "mkdir $vm/$name && chmod 0777 $vm/$name"
python3 -B "$T/watch.py" "$W/watch-$name" --platform podman --name "$container" \
  --seconds 3600 --reserve 3 --volumes "$vm/$name" "$vm/$name/workload/state" -- \
  python3 -B "$T/isolate.py" "$W/$name" podman run --name "$container" --network=none \
  --rm --cpus=6 --memory=8g --volume "$vm/$name:/evidence:Z" --volume "$vm/bin:/candidate:ro,z" \
  --user 1000:1000 -e SLIMFAAS_SWEEP --workdir /src --entrypoint python3 "$image" \
  /src/.bin/run-platform-workload.py --runtime /candidate/SlimFaas --output /evidence/workload \
  --source-commit "$F" --benchmark /tools/sweep/SlimFaas.Benchmarks \
  --memorylab /tools/memorylab/SlimFaas.MemoryLab --suite http --duration 12 --warmup 0 \
  --repetitions 1 --concurrency 256 --variant before --ordinal 1 --payload-bytes 4096 \
  --no-http-journal --wal-chunk-bytes 65536
podman machine ssh "tar -C $vm/$name -cf - ." | tar -xf - -C "$W/$name"
unset SLIMFAAS_SWEEP
```

Follow [dedicated kind preparation](../lts-platform.md#recreate-kind-runs)
with cluster `slimfaas-lts398-a30`, private kubeconfig and a **new**
`/var/home/core/slimfaas-pr506/a30runs` mount at `/evidence/runs`.
Use `docker.io/kindest/node@sha256:a1ed56cfb0e7b93589bdf97c8cd566405a265939e3620fc4f5de89adff580ae5`.
Stop if the cluster, volume root or any destination already exists. The
staged `.diag` includes the frozen Linux sweep, flow and meter binaries.
The script checks cluster identity and worker UIDs before changing only
peer pod egress in disposable pod network namespaces.

```bash
sed 's/-p30/-a30/g;s|core/slimfaas-pr506/runs/|core/slimfaas-pr506/a30runs/|g' \
  "$Q/kind.py" > "$W/kind.py"
run_kind_offer() {
  local name=$1 ns="slimfaas-pr506-a30$1"
  python3 -B "$T/watch.py" "$W/watch-$name" --platform kubernetes \
    --config "$W/kubeconfig" --name "$ns" --seconds 4200 --reserve 5 \
    --volumes "/var/home/core/slimfaas-pr506/a30runs/$ns/state" -- \
    python3 -B "$T/isolate.py" "$W/$name" python3 -B "$W/kind.py" "$W" "$@"
}
for delay in 0 500 1000 2000 5000; do
  run_kind_offer "d$delay" 64 "$delay" meter idlex15,500x12,1900x12
done
python3 -B "$Q/pods.py" "$W" "$W"/{d0,d500,d1000,d2000,d5000}
python3 -B "$Q/rates.py" "$W/summary" "$W"/{d0,d500,d1000,d2000,d5000}
```

The following kind endurance commands remain unexecuted. Check space,
controller timeout and pod resource limits before each. Advance past 1,900
only after stable departures, arrivals and drains.

```bash
# Extend the disposable launcher's 200 five-second polls to cover 30 minutes.
sed -i '' 's/for _ in range(200):/for _ in range(720):/' "$W/kind.py"
run_kind_offer short64k 64 0 guard 500x12,1000x12,1900x20
run_kind_offer ten64k 64 0 guard 1900x600
run_kind_offer half64k 64 0 guard 1900x1800
run_kind_offer high25k 64 0 guard 2500x12
run_kind_offer high30k 64 0 guard 3000x12
```

## Independent hosts, pending

Provision three identical gateways with separate physical storage, a target
host and a generator. Install independent free-space monitoring on each
volume and a supervisor that terminates the producer on a stale heartbeat
or reserve breach and bounds drain. The local VM watchdog cannot supervise
remote machines. Record CPU sets, limits, devices, clocks and the same
source, options and image hashes. Configure the test function
`benchmark-latency` to reach `TARGET` and supply the actual gateway URLs.
Use a fresh deployment per role with a consistent WAL size, preserving
existing disks. Run the target on its own host with the matching driver.

```bash
dotnet "$DRIVER" target --port 31080
```

On the separate generator, under that supervisor, use the following
commands with `OUT` a fresh absolute path. Record clock offset and error
bounds before and after each run. Omit cross-host latency subtraction if
clock uncertainty is material. Keep local elapsed times and ID joins.

```bash
for host in "$GW1_HOST" "$GW2_HOST" "$GW3_HOST" "$TARGET_HOST" localhost; do
  ssh "$host" chronyc tracking
done
dotnet "$DRIVER" run --profile async-queue --slimfaas-url "$GW1" \
  --node-urls "$GW1,$GW2,$GW3" --direct-url "$TARGET" --payload-bytes 2097152 \
  --concurrency 1,16 --warmup 3 --duration 12 --repetitions 1 \
  --async-paced-messages 60 --output "$OUT/closed"
INTAKE_PLAN="$step" dotnet "$INTAKE_DRIVER" run --profile async-queue \
  --slimfaas-url "$GW1" --node-urls "$GW1,$GW2,$GW3" --direct-url "$TARGET" \
  --concurrency 16 --duration 12 --repetitions 1 --output "$OUT/intake"
```

Use the stock driver on both ends for the first command and the instrumented
driver on both ends for the second. The split-function overlay uses a second
loopback target and requires adapting its receipt URL for remote hosts.
Repeat in ABBA then BAAB order. Only compare matching load and durability.

## Interpreting and resuming analysis

* `intake.csv` groups by stage, function and size. `issued_s` counts actual
  starts before the plateau deadline. `late_slots` counts departures delayed
  at least one interval. The sender pool caps outstanding HTTP calls.
  `accepted_s`, `arrived_s`, `read_s` and `confirmed_s` count events before
  that deadline. Arrival precedes the deliberate pause and body read.
  `drain_s` starts after the last HTTP response. `verified_s` and
  `useful_MiB_s` include drain, receipt collection and the separately timed
  offline join. Direct controls use 204. `plain` skips hashing. Other varied
  stages use 32 precomputed random buffers per size from seed 398.
* Compare UTC timestamps only within the same machine or VM. Worker probes
  are separate from destination receipts. Buffered tails were incomplete
  in some stages (22/24 in `one`, 247/250 in `stepf`, 944/949 in `b32`).
  Blank fields are unavailable. Use the worker traces only where covered.
  `stock.csv` combines applied maxima from instrumented builds with sampled
  Files inventories and counters. PUT reservations exclude background pulls.
* Run `python3 -B "$T/evidence.py" "$W" "$W/summary"` on the original raw
  layout to regenerate matrix, resource, copy and recovery tables. For a
  subset use `python3 -B "$Q/review.py" "$W/summary" "$W/macab"` after
  controls. Keep rate outputs in separate folders per series. The repository
  includes summaries only. Regenerating from new runs changes timing values.
* The guard interrupted the second kind BAAB block and a fresh retry, one
  long macOS role, an early restore and the first 30-minute Podman run
  at 25:31. Only the complete first BAAB block is tabulated, with the
  campaign marked incomplete. Fresh `longretry` and `phalfr` completed.
  The first Linux partition setup was rejected before injection. The
  corrected harness used a nested network namespace. The original copies
  and receipts stayed separate. Early Mac runs left SSH samplers alive
  between roles. They were stopped and subsequent samplers had their own
  process group. All 19 kind shutdown reports passed before teardown.
  Remaining space of about 23 GiB precluded another 25 GiB kind start.
