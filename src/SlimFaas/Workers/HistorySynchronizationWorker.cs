using DotNext.Net.Cluster.Consensus.Raft;
using Microsoft.Extensions.Options;
using SlimFaas.Database;
using SlimFaas.Options;

namespace SlimFaas;

public class HistorySynchronizationWorker(
    IReplicasService replicasService,
    HistoryHttpMemoryService historyHttpMemoryService,
    HistoryHttpDatabaseService historyHttpDatabaseService,
    ILogger<HistorySynchronizationWorker> logger,
    ISlimDataStatus slimDataStatus,
    IOptions<WorkersOptions> workersOptions,
    IRaftCluster? cluster = null)
    : BackgroundService
{
    private readonly int _delay = workersOptions.Value.HistorySynchronizationDelayMilliseconds;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        historyHttpMemoryService.InvalidateView();
        await slimDataStatus.WaitForReadyAsync();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_delay, stoppingToken);
                await SynchronizeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                historyHttpMemoryService.InvalidateView();
                logger.LogGlobalErrorInHistorySynchronizationWorker(e);
            }
        }
    }

    internal async Task SynchronizeAsync(CancellationToken token)
    {
        long started = historyHttpMemoryService.Clock.GetTimestamp();
        long through = DateTime.UtcNow.Ticks;
        var leadership = cluster?.LeadershipToken ?? default;
        var consensus = cluster?.ConsensusToken ?? default;
        var functions = replicasService.Deployments.Functions;
        if (functions.Count == 0)
        {
            historyHttpMemoryService.InvalidateView();
            return;
        }

        var names = functions.Select(static f => f.Deployment).ToArray();
        var ticks = await historyHttpDatabaseService.ReadActivityAsync(names, token);
        List<Task>? writes = null;
        for (int i = 0; i < names.Length; i++)
        {
            string name = names[i];
            if (Reconcile(name, ticks[i]) is not { } checkpoint) continue;
            (writes ??= []).Add(historyHttpDatabaseService.SetTickLastCallAsync(name, checkpoint));
            if (writes.Count == 128)
            {
                await Task.WhenAll(writes);
                writes.Clear();
                token.ThrowIfCancellationRequested();
            }
        }
        if (writes is { Count: > 0 }) await Task.WhenAll(writes);
        historyHttpMemoryService.CheckpointedThrough(through);
        historyHttpMemoryService.ConfirmView(names, leadership, consensus, started, _delay);
    }

    private long? Reconcile(string name, long stored)
    {
        // Sample the clock after reading local activity. A request racing either
        // the active-call refresh or clock correction wins the conditional merge.
        long observed = historyHttpMemoryService.GetTicksLastCall(name);
        long now = DateTime.UtcNow.Ticks;
        if (stored > now)
        {
            logger.LogHistorySynchronizationWorkerTicksInDatabaseIsSuperiorToNow(TimeSpan.FromTicks(stored - now), name);
            stored = now;
        }
        if (observed > now)
            logger.LogHistorySynchronizationWorkerTicksMemoryIsSuperiorToNow(TimeSpan.FromTicks(observed - now), name);

        long local = historyHttpMemoryService.HasActiveCalls(name) ? now : Math.Min(observed, now);
        long latest = Math.Max(stored, local);
        if (latest != observed)
        {
            if (stored > local) logger.LogHistorySynchronizationWorkerSynchronizingHistoryForToFrom(name, stored);
            historyHttpMemoryService.MergeObservation(name, observed, latest);
        }
        if (local <= stored) return null;
        logger.LogHistorySynchronizationWorkerSynchronizingHistoryForToFrom2(name, local);
        return local;
    }
}
