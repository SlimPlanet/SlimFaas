set -eu -o pipefail
[[ "$DEPTH_VM_RUN" =~ ^[a-z][a-z0-9]+$ ]] || exit 2
name=$1;platform=$2;plan=$3
test ! -e artifacts/platform-measurement.json
test ! -e "$E/$name"
[[ "$name" =~ ^[a-z0-9]+$ ]]
case "$plan" in 500x12,1000x12,1900x20|1900x600|1900x1800) ;; *) exit 2 ;; esac
shasum -a 256 -c "$E/common.sha" >/dev/null
test "$V" = "$(cat "$E/runtime.commit")"
test -z "$(env|grep -Ei '^(SlimFaas__Async|SlimData__|SLIMFAAS_SWEEP|SLIMFAAS_PROBES|INTAKE_PLAN)' || true)"
test -z "$(podman ps -q)"
remote=/var/home/core/slimfaas-pr506/${DEPTH_VM_RUN:?}
dest="$remote/$name"
container=slimfaas-pr506-${DEPTH_VM_RUN:?}$name
image=sha256:$(cut -d' ' -f1 "$A/diag-id")
test "$image" = "sha256:$(podman image inspect --format '{{.Id}}' localhost/slimfaas-lts398:diag-p30 | sed 's/^sha256://')"
pre=$(df -k "$E"|tail -1|awk '{printf "%.0f",$4*1024}')
vm=$(podman machine ssh 'df -k /'|tail -1|awk '{printf "%.0f",$4*1024}')
echo "$(date -u +%FT%TZ) $name $pre $vm" |tee -a "$E/preflight"
if [ "$platform" = linux ]; then
  minimum=84300000000
  reserve=5
  podman machine ssh "cd $remote && sha256sum --quiet -c -" < "$R/fixed-linux.sha"
else
  minimum=83100000000
  reserve=3
fi
test "$pre" -gt "$minimum" && test "$vm" -gt "$minimum" || exit 3
mkdir "$E/$name";touch "$E/$name/.keep"
printf '%s\n' "$name $platform 64 fixed $plan" > "$E/$name/plan"
args=(--suite http --duration 12 --warmup 0 --repetitions 1 --concurrency 256 --variant before --ordinal 1 --payload-bytes 4096 --no-http-journal --wal-chunk-bytes 65536 --source-commit "$V")
guard=(caffeinate -i python3 -B "$E/watch.py" "$E/watch-$name" --seconds 3600 --reserve "$reserve")
launch=(python3 -B "$T/isolate.py" "$E/$name")
if [ "$platform" = mac ]; then
  export SlimData__IncrementalSnapshots=true SLIMFAAS_SWEEP="$plan"
  launch+=(python3 -B .bin/run-platform-workload.py --runtime "$R/final/SlimFaas" --output "$E/$name/workload" --benchmark "$W/sweep/SlimFaas.Benchmarks.dll" --memorylab "$W/memory/SlimFaas.MemoryLab.dll" "${args[@]}")
elif [ "$platform" = linux ]; then
  podman machine ssh "test ! -e $dest && mkdir $dest && chmod 0777 $dest"
  guard+=(--platform podman --name "$container" --volumes "$dest" "$dest/workload/state" "$dest/workload/state/data/slimfaas-0" "$dest/workload/state/data/slimfaas-1" "$dest/workload/state/data/slimfaas-2")
  launch+=(podman run --name "$container" --network=none --rm --cpus=6 --memory=8g --volume "$dest:/evidence:Z" --volume "$remote/bin:/candidate:ro,z" --entrypoint python3 --workdir /src --user 1000:1000 -e "SlimData__IncrementalSnapshots=true" -e "SLIMFAAS_SWEEP=$plan" "$image" -B /src/.bin/run-platform-workload.py --runtime /candidate/SlimFaas --output /evidence/workload --benchmark /tools/sweep/SlimFaas.Benchmarks --memorylab /tools/memorylab/SlimFaas.MemoryLab "${args[@]}")
else exit 2;fi
status=0
"${guard[@]}" -- "${launch[@]}" > "$E/$name.log" 2>&1 || status=$?
echo "$status" > "$E/$name.exit"; tail -3 "$E/$name.log"|cut -c1-160
test ! -f artifacts/platform-measurement.json
if [ "$platform" = linux ];then
 if podman container exists "$container";then exit 2;fi
 test "$(df -k .|tail -1|awk '{print $4}')" -gt 78906250 || exit 4
 podman machine ssh "tar -C $dest -cf - ." |tar xf - -C "$E/$name" 2> "$E/$name-export.err"
fi
bash "$E/after.sh" "$name" "$status"
