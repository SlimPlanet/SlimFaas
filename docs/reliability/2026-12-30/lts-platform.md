# WAL geometry and replication on ARM64

This continues [the producer and memory study](../2026-12-29/lts-ready.md) for #398 and #615.
All runtime comparisons use `4e63871b67436d5210a934504bccc9d8abf838a1` on both sides.
The campaign started at `cf743b1896be3d3c9a1d82ad3893bc351562ebe2`.
There is no change to the runtime, to the gate or to existing volumes.

## Short calibration

One ABBA block uses four new three-node clusters with the same application binary.
A uses the system page size. B pre-creates the three markers only on empty storage.
Every role has 4 KiB requests, 16 steady clients, 3 seconds of warm-up, 12 seconds per steady case,
60 paced requests and the standard burst and scaling cases. Each role starts a new supervisor and driver.
The four AB comparisons and two same-geometry comparisons reuse the roles within a block.
They are correlated. See [individual roles](platform/roles.csv), [comparisons](platform/checks.csv)
and [scaling](platform/scale.csv). Rates include the driver's recorded completion window for delivery.
Resource values cover the three runtimes including drain for asynchronous traffic.
Allocation deltas use the nearest complete three-node scrapes. The last snapshot gauge may refer to a previous phase.

On the M4 Pro (macOS arm64, 14 cores, 48 GiB, APFS, 16 KiB pages, Release Native AOT),
32 KiB failed two AB comparisons on paced traffic. The same candidate failed its own control.
64 KiB passed all four AB comparisons with 1,349 and 1,364 steady accepts/s against 1,099 and 1,127.
The control at 16 KiB in that block also failed, so repeating the faster geometry under a fixed load matters.

## Reproduction

Use an empty absolute directory in `W`. Archive the runtime SHA above with `git archive`.
Publish `src/SlimFaas` to `$W/guard` in Release for `osx-arm64` with `-p:SkipClientAppBuild=true`
and `-p:SourceRevisionId=$G`. Copy the Release net11.0 benchmark driver's build output to
`$W/official`. Point `$W/memory` at the common MemoryLab build from
`741cd725a739364c57ac3bf77b61c9d6016db595` (unused in HTTP workloads).
Use .NET SDK 11.0.101. Keep all raw evidence outside the checkout's tracked files.

```bash
G=4e63871b67436d5210a934504bccc9d8abf838a1
Q=docs/reliability/2026-12-30/platform
echo "$G" > "$W/guard.commit"
for n in 32 64; do
  python3 "$Q/matrix.py" "$W" "m$n" macos 16 "$n"
  code=0
  python3 .bin/run-platform-matrix.py --config "$W/m$n.json" --blocks http --output "$W/m$n" || code=$?
  test "$code" -le 1 && test -s "$W/m$n/matrix.json" || exit 2
  python3 -B "$Q/controls.py" "$W/m$n"
  dotnet "$W/official/SlimFaas.Benchmarks.dll" report --campaign "$W/m$n" --output "$W/m$n/publication.md"
done
python3 -B "$Q/review.py" "$W" "$W/m32" "$W/m64"
```
