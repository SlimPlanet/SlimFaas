set -eu
export E="$R/endure" V=$(cat "$R/fixed")
if test "$1" = init; then
    shasum -a 256 "$R/final/SlimFaas" "$W/sweep/SlimFaas.Benchmarks.dll" "$A/stage/sweep/SlimFaas.Benchmarks" "$E/watch.py" "$T/isolate.py" "$Q/rates.py" "$Q/review.py" .bin/run-platform-workload.py > "$E/common.sha"
    exit
fi
platform="$1"; shift
case "$platform" in
  mac) prefix=m; samples=7; minimum=83100000000;;
  linux) prefix=fresh; samples=25; minimum=84300000000;;
  *) exit 2;;
esac
for duration in "$@"; do
    case "$duration" in
        short) plan=500x12,1000x12,1900x20;;
        ten) plan=1900x600;;
        half) plan=1900x1800;;
        *) exit 2;;
    esac
    test ! -f artifacts/platform-measurement.json
    test -z "$(podman ps -q)"
    for ((i=1; i<=samples; i++)); do
        bash "$R/space" "$prefix$duration-$i" "$minimum" >>"$E/stability"
        if test "$i" != "$samples";then sleep 5;fi
    done
    bash "$E/run.sh" "$prefix$duration" "$platform" "$plan"
    test ! -f artifacts/platform-measurement.json
    test -z "$(podman ps -q)"
    if test "$platform" = linux; then podman machine ssh 'sudo fstrim -v /'; fi
done
