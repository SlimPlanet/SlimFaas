# 64 KiB WAL endurance replay, 31 December 2026

**Keep the current WAL default.** Each platform delivered every accepted
ID during the 10 and 30 minute runs. At 30 minutes the mean delivered rate
was within 0.12% of the requested rate, including drain. HTTP acceptance
p99 increased on both platforms. Starts were uneven even though the
generator caught up. This series tests endurance at one size. It cannot
establish a causal effect of WAL geometry.

[All rates and resources](endurance/rates.csv) · [Free space and build hashes](endurance/disk.csv) ·
[Prior measurements](../2026-12-30/lts-admission.md#fixed-offers-at-4-kib-only)

## Results

The four long runs at 1,900 messages/s reconciled **9,120,000 unique
deliveries** across separate runs. Each 10-minute run sent 1,140,000
requests and each 30-minute run sent 3,420,000. Zero failures, missing
IDs or duplicates in completed runs. The 112,000 short-control messages
are separate. The driver validates receipts by ID. This series provides
no body digest or exactly-once guarantee.

Each cell with two values shows the previous run followed by the replay.
The earlier [macOS](../2026-12-30/admission/endurance/rates.csv) and
[Podman](../2026-12-30/admission/linux/rates.csv) runs used `dfd0bfd1`.

| Platform | Minutes | Delivered/s incl. drain | HTTP p99 ms | Arrival p99 ms | Start lag p99 ms | Peak sent minus arrived |
| --- | ---: | --- | --- | --- | --- | --- |
| macOS | 10 | 1896.67 → 1894.32 | 40 → 211 | 1594 → 610 | 518 → 337 | 8750 → 2634 |
| macOS | 30 | 1897.87 → 1897.91 | 43 → 283 | 919 → 706 | 334 → 391 | 11334 → 2333 |
| Podman | 10 | 1895.97 → 1895.19 | 334 → 506 | 2452 → 1374 | 2478 → 693 | 14278 → 6462 |
| Podman | 30 | 1897.76 → 1898.02 | 234 → 535 | 1039 → 1218 | 690 → 763 | 9421 → 3574 |

The short 1,900/s controls reached arrival p99 of 42 ms on macOS and
62 ms on Podman. Over 30 minutes, max start lag reached 836 and 1,623 ms.
60.5% and 67.5% of starts were at least one requested interval (0.526 ms)
late. The 256-sender cap permits catch-up bursts. HTTP time begins with
the actual send and arrival is recorded before target body consumption.
Neither metric includes time waiting for a sender. Do not extrapolate the
means to 2,500 or 3,000/s.

At 30 minutes the three runtime processes peaked at 826 MiB combined on
macOS and 747 MiB in Podman. CPU cost was 1.41 and 0.77 ms per completed
request in the monitored window. Drains took 1.98 and 1.86 s. The three
process identities remained stable, CPU counters were monotonic and the
sampled leader lease holder did not change. The largest gap between
per-node process samples was 0.56 s or less across the four long runs.
One run per duration on the same physical host cannot isolate the cause
of the tail changes.

## Disk guard

All sizes below are decimal GB. The independent watcher sampled the host
every 0.5 s and the VM approximately every second. It took the minimum
across the monitored paths on each system. Each launch required more than
81.9 GB on both. The stop threshold was 80.7 GB, providing a margin above
the requested 80 GB. Only samples within the watched window are included.
There was no archival or cleanup during the measurements.

| Attempt | Mac before / min | VM before / min | Result |
| --- | --- | --- | --- |
| macOS short | 82.91 / 82.82 | 116.24 / 116.24 | Complete |
| macOS 10 min | 82.94 / 82.62 | 116.24 / 116.24 | Complete |
| macOS 30 min | 82.64 / 81.63 | 116.24 / 116.24 | Complete |
| Podman short, first attempt | 82.00 / 80.13 | 116.24 / 116.16 | Interrupted |
| Podman short, fresh retry | 85.48 / 85.42 | 117.83 / 117.74 | Complete |
| Podman 10 min | 85.33 / 84.94 | 117.76 / 117.59 | Complete |
| Podman 30 min | 84.71 / 84.31 | 117.61 / 117.28 | Complete |

The first Podman attempt tripped the guard during the 1,900/s step.
The workload recorded exit −15. Its data is retained separately and all
its stages are excluded from the performance results. Host space dropped
below 80 GB **after shutdown**. Subsequent launches also required seven
consecutive host checks at five-second intervals with at least 82.2 GB
free. The campaign used new state on every launch. The kind endurance
extension remains pending. With under 4 GB of host headroom at the end,
there was insufficient room for the dedicated cluster and its 5 GiB
reserve above the requested floor.

## Replay and audit

Started at `e34a711eeffc5e1ed8991c105671807ab95d7dfc` on #643. The runtime
tree matched `74abd232f5aa422562d5b608a43956b3934b316c`. The generator and
target used the same `4e63871b` sweep as the prior series. The production
admission budgets remained disabled. Each fresh cluster had three
`slimdata-chunk-size` markers containing `65536`. The payload was 4,096
bytes and the client HTTP journal was disabled. The driver schedules the
steps in `SLIMFAAS_SWEEP`, overriding the nominal launcher duration.

Use the [previous replay procedure](../2026-12-30/admission/REPLAY.md#endurance-and-kind)
with fresh paths, the `resumed` binary in place of `product` on macOS,
and `F=74abd232f5aa422562d5b608a43956b3934b316c` for both platforms.
The Mac used Release Native AOT with SDK 11.0.101. Podman used six CPUs,
8 GiB and `--network=none` in the same seven-CPU Linux VM. Mount a trimmed
managed build of that revision at `/candidate`. The SHA-256 of
`SlimFaas.dll` was `a92ba0a2b008dd642bf60b038729e39f43573501e1a92d915953d7596cece7a6`.
The tools image ID was `360299251845e2ce812aec53cfd5285d87e48cb48bd12bd793f402acf9949a30`.
Linux publish retained the earlier IL2104 warnings in MemoryPack.Core,
System.Private.CoreLib and System.Configuration.ConfigurationManager.

```bash
# Use a private copy of the watcher and --reserve 3 with this floor.
sed 's/^MINIMUM = 20 \* GIB/MINIMUM = 80_700_000_000 - 3 * GIB/' \
  "$T/watch.py" > "$E/watch.py"
# Plans in order, one fresh role per plan per platform.
plans=(500x12,1000x12,1900x20 1900x600 1900x1800)
```

Keep the separate preflight and stability checks. Use `--wal-chunk-bytes 65536`,
`--concurrency 256`, `--warmup 0`, `--repetitions 1` and `--no-http-journal`.
The retained local root `artifacts/lts-398-endurance-20261231` includes
the exact launch scripts, partial attempt, raw samples and SHA-256 indexes.
To regenerate the tables on that host, set `E` to this root, `Q` to the
previous platform scripts and `OUT` to a fresh analysis directory.

```bash
mkdir "$OUT"
for name in mshort mten mhalf pshort2 pten phalf; do
  mkdir "$OUT/$name"
  python3 -B "$Q/rates.py" "$OUT/$name" "$E/$name"
  cmp "$E/$name/rates.csv" "$OUT/$name/rates.csv"
done
python3 -B docs/reliability/2026-12-31/endurance/check.py "$E" "$OUT"
```
