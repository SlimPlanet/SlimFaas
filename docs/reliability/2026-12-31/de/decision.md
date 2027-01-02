# Selecting the sequential writer before the million-message runs

On 2026-12-31 UTC we ran the [two pilot blocks](pilot.csv) at 52d54e4a.
Each row used Native AOT, three Local processes, fresh stores, 32 producers
and 128-byte bodies. Both B C D D C B blocks reconciled all IDs after restart.
CPU is summed across members per message. RSS here sums individual peaks,
which need not coincide. The HTTP p99 measures enqueue requests.

At 10k, drain ranged from 16.0 to 17.7 s across all modes. At 100k, D took
132.23 and 121.81 s versus B's 132.10 and 126.78 s. D used 1.175 and 1.092
CPU ms per delivered message versus 1.214 and 1.138 for B. D cut summed
serialization time from 3.17/3.09 to 1.98/1.97 s. Its RSS was 1.28/1.29 GB
against 1.36/1.24 GB and its enqueue p99 was 17.79/18.08 ms against
17.87/17.37 ms. D wrote blocks in both drains with zero clone attempts,
comparisons or reuse. C drained in 132.28/117.25 s. It reused all 296/298 MB
compared during fill and none of 1.63/1.62 GB compared during drain.

**Choose B for E's fallback.** The encoding saves serialization work, but
the drain difference changes sign and neither memory nor latency is reliably
better. Time drift also affects C. These are exploratory observations.

Test the following rule before freezing the runtime. Allow a probe once a
source and at least 64 KiB of indexed queue payload exist. Require at least
64 KiB actually compared in one committed snapshot for feedback. This
excludes short tails and requires roughly one encoder buffer of evidence.
After two significant results strictly below 10%, use B. Try C on every
eighth eligible publication, returning to C only above 30%. This leaves
seven sequential writes per unsuccessful probe and separates the switching
thresholds. No phase or producer hints enter the writer.

## Freeze after the E pilots, before the main campaign

The candidate E binary (SHA-256
`fb2f242b7e48685254802f0a4d5f6ac1e0a49b27b422eea70d5e4c323f0b708b`)
delivered all 10k and 100k messages. Fill/restart/drain times in seconds were
3.57/2.30/16.86 and 34.81/3.77/131.35. The smaller pilot produced only nine
publications across all nodes. At 100k, 93 publications included three seeds
and 15 successful clone writers in the first generation, reusing all
290,957,436 bytes compared. After restart each member observed two low ratios
and switched to B. The three members made 63 sequential choices and six
periodic probes. All 362,100,117 compared drain bytes missed.

Keep the proposed thresholds and probe interval. On a missing source or
unsupported platform, write B. An attempted but failed clone also writes B.
After successful publication it backs off filesystem attempts until the
eighth eligible snapshot. A failed publication supplies no feedback.
A result below the byte minimum cannot break or extend a low streak.
A restart or incoming snapshot clears the history. No state is replicated.

The two-queue test publishes a pair of commands per snapshot. Through
36 publications without restart it adds eight batches, removes six, adds
four and then races producers and removals at 48 items per queue. The two
low drain samples give B after publication 10. Probe 18 restores C, turnover
returns to B after 20, and probes 28 and 36 leave B selected. Each published
body is checked against standard serialization. The serializer fixture
supplies private copies on any filesystem. The WAL fixture uses real clones
when available. These are deterministic path tests, not throughput estimates.
