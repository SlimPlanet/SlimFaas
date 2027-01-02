set -eu -o pipefail
export BROOT="$R"
V=$(cat "$R/fixed")
O=$(git rev-parse 74abd232)
P28="$PWD/docs/reliability/2026-12-28/final/replay"
official="$W/official/SlimFaas.Benchmarks.dll"
precheck(){
    test ! -f artifacts/platform-measurement.json
    test -z "$(podman ps -q)"
    bash "$R/space" "$1" "$2"
    test ! -e "$R/$1"
}
retention(){
    test ! -f artifacts/platform-measurement.json
    python3 -B .bin/prune-benchmarks.py --days 30 > "$R/$1-prune.log"
    if grep -q '^Dry run: 0 files' "$R/$1-prune.log"; then python3 -B .bin/prune-benchmarks.py --days 30 --apply >> "$R/$1-prune.log"; fi
}
run_guarded(){
    local label=$1 limit=$2
    shift 2
    local status=0
    caffeinate -i python3 -B "$R/controls/watch.py" "$R/watch-$label" --seconds "$limit" --reserve 3 -- \
      python3 -B "$T/isolate.py" "$R/$label" "$@" > "$R/$label.log" 2>&1 || status=$?
    echo "$status" > "$R/$label.exit"
    tail -3 "$R/$label.log" |cut -c1-190
    retention "$label"
    test "$status" = 0 && test ! -f "$R/watch-$label/INCOMPLETE" || return 2
}
run_chaos(){
    local label=fail$1
    precheck "$label" 82600000000
    export SlimData__IncrementalSnapshots=true
    run_guarded "$label" 2100 python3 -B "$T/recover.py" "$1" --runtime "$R/final/SlimFaas" \
      --output "$R/$label" --source-commit "$V" --production-snapshots --scenarios payloads,chaos,restarts \
      --payload-sizes 4096,1048576,1048577,2097152 --durations 1,5 --roles follower,leader,quorum --concurrency 3
}
run_matrix(){
    local name=$1 direction=$2 size=$3 clients=$4 seconds=$5 status=0
    precheck "$name" 82700000000
    export SlimData__IncrementalSnapshots=true
    python3 -B - "$name" "$direction" "$size" "$clients" "$seconds" "$O" "$V" <<'PY'
from pathlib import Path
import os,json,sys
name,direction,size,clients,seconds,baseline,commit=sys.argv[1:]
out=Path(os.environ["BROOT"])
w=Path(os.environ["W"])
driver=str(w/"official/SlimFaas.Benchmarks.dll")
config=dict(environment="macos", benchmark=driver,compare_command=["dotnet",driver],
            memorylab=str(w/"memory/SlimFaas.MemoryLab.dll"),
            workload_args=["--duration",seconds,"--warmup","3","--repetitions","1","--payload-bytes",
                           size,"--concurrency",clients,"--async-paced-messages","60","--no-http-journal"])
arms=[(w/"resumed/SlimFaas",baseline),(out/"final/SlimFaas",commit)]
if direction=="ba": arms.reverse()
for label,(path,sha) in zip(["before","after"],arms,strict=True):
    config[label]=str(path)
    config[label+"_commit"]=sha
with (out/(name+".json")).open("x") as stream:json.dump(config,stream,indent=2)
PY
    caffeinate -i python3 -B "$R/controls/guarded.py" --config "$R/$name.json" --blocks http --output "$R/$name" >"$R/$name.log" 2>&1 || status=$?
    echo "$status" > "$R/$name.exit"
    tail -4 "$R/$name.log"|cut -c1-190
    retention "$name"
    test -s "$R/$name/matrix.json" || return 2
    touch "$R/$name/.keep"
    dotnet "$official" report --campaign "$R/$name" --output "$R/$name/publication.md" >>"$R/$name.log" 2>&1
    python3 -B "$N/depth/references.py" "$R/$name" >>"$R/$name.log" 2>&1
}
run_metrics(){
    local name=$1 order=$2 base="$R/pair$1"
    precheck "$name" 82500000000
    mkdir "$base"
    ln -s "$W/worker" "$base/worker"
    if test "$order" = "ab"; then
        ln -s "$W/resumed" "$base/ref";ln -s "$R/final" "$base/final"
        echo "$O" > "$base/ref.commit";echo "$V" > "$base/final.commit"
    else
        ln -s "$R/final" "$base/ref";ln -s "$W/resumed" "$base/final"
        echo "$V" > "$base/ref.commit";echo "$O" > "$base/final.commit"
    fi
    export SlimData__IncrementalSnapshots=true
    run_guarded "$name" 1700 env R="$base" D="$official" python3 -B "$P28/admit.py" "$name" Metrics
    dotnet "$official" report --campaign "$base/$name" --output "$base/$name/publication.md"
}
case "$1" in
  matrix)shift;run_matrix "$@";;
  metrics)shift;run_metrics "$@";;
  chaos)shift;run_chaos "$@";;
  *)exit 2;;
esac
