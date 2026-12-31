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
