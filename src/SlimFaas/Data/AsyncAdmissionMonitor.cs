using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Net.Cluster.Consensus.Raft.StateMachine;
using SlimData;
using SlimFaas.Database;

namespace SlimFaas;

internal sealed class AsyncAdmissionMonitor(AsyncAdmissionGate admission, IRaftCluster cluster,
    SlimPersistentState state, ISlimDataProtocolCompatibility compatibility) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        long? watermark = null;
        do
        {
            bool ready = SlimDataReadiness.IsReady(cluster, state, compatibility);
            if (!ready) watermark = null;
            bool caughtUp = false;
            if (ready && cluster.AuditTrail is WriteAheadLog wal)
            {
                // Require progress through the last sampled commit, even if writes never stop.
                long committed = wal.LastCommittedEntryIndex;
                watermark ??= committed;
                caughtUp = wal.LastAppliedIndex >= watermark.Value;
                if (caughtUp) watermark = committed;
            }
            admission.Observe(ready, caughtUp);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
