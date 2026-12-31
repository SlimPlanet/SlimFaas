set -eu -o pipefail
[[ "$DEPTH_VM_RUN" =~ ^[a-z][a-z0-9]+$ ]] || exit 2
V=$(cat "$R/fixed")
name=$1; shift
[[ "$name" =~ ^[a-z0-9]+$ ]]
remote=/var/home/core/slimfaas-pr506/${DEPTH_VM_RUN:?}
dest="$remote/$name"
container=slimfaas-pr506-${DEPTH_VM_RUN:?}$name
image=sha256:$(cut -d' ' -f1 "$A/diag-id")
test ! -e artifacts/platform-measurement.json
test ! -e "$R/$name"
test -z "$(podman ps -q)"
bash "$R/space" "$name" 84300000000
podman machine ssh "cd $remote && sha256sum --quiet -c -" < "$R/fixed-linux.sha"
podman machine ssh "test ! -e $dest && mkdir $dest && chmod 0777 $dest"
opts=(-e PYTHONDONTWRITEBYTECODE=1)
case "$name" in
  fault*)
    mode=true
    case "$name" in
      faultci*) mode=false
        fault_args=(--scenarios api,diskfull,job-diskfull,restarts --durations 15 --recovery-timeout 300 --port-base 25120);;
      faultprod*) fault_args=(--production-snapshots --scenarios diskfull,job-diskfull --durations 15 --concurrency 3);;
      *) fault_args=(--production-snapshots --scenarios diskfull,job-diskfull --durations 1 --concurrency 3);;
    esac
    opts=(--tmpfs /isolated:rw,nosuid,nodev,size=128m,mode=1777 -e "SlimData__IncrementalSnapshots=$mode")
    run=(sh -ec 'printf "slimdata-local-chaos-v1\n" > /isolated/.slimdata-chaos-volume
    trap "cp -a /isolated/state /evidence/retained-state" EXIT
    python3 -B .bin/test-slimdata-local-chaos.py --runtime /candidate/SlimFaas --output /evidence/result --state-directory /isolated/state "$@"' replay --source-commit "$V" "${fault_args[@]}");;
  *)
    run=(python3 -B .bin/run-admission-backlog.py --depth --incremental --runtime /candidate/SlimFaas --driver /ldriver/SlimFaas.Benchmarks --output /evidence/result --concurrency 32 --timeout 7200 "$@");;
esac
mkdir "$R/$name"
touch "$R/$name/.keep"
status=0
caffeinate -i python3 -B "$R/controls/watch.py" "$R/watch-$name" --seconds 3600 --reserve 3 --platform podman --name "$container" --volumes "$dest" "$dest/result/state" "$dest/result/state/data/slimfaas-0" "$dest/result/state/data/slimfaas-1" "$dest/result/state/data/slimfaas-2" -- python3 -B "$T/isolate.py" "$R/$name" podman run --name "$container" --network=none --rm --cpus=6 --memory=8g --volume "$dest:/evidence:Z" --volume "$remote/bin:/candidate:ro,z" --volume "$remote/driver:/ldriver:ro,z" --volume "$remote/bench:/bench:ro,z" --workdir /bench --user 1000:1000 "${opts[@]}" --entrypoint "${run[0]}" "$image" "${run[@]:1}" >"$R/$name.log" 2>&1 || status=$?
echo "$status" > "$R/$name.exit"
tail -7 "$R/$name.log"|cut -c1-172
test ! -e artifacts/platform-measurement.json
if podman container exists "$container"; then exit 2; fi
bash "$R/space" "export-$name" 81100000000
podman machine ssh "tar -C $dest -cf - ." |tar xf - -C "$R/$name" 2> "$R/$name-export.err"
python3 -B .bin/prune-benchmarks.py --days 30 > "$R/$name-prune.log"
if grep -q '^Dry run: 0 files' "$R/$name-prune.log"; then python3 -B .bin/prune-benchmarks.py --days 30 --apply >> "$R/$name-prune.log";fi
test "$status" = 0 && test ! -f "$R/watch-$name/INCOMPLETE"
