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
    IOptions<WorkersOptions> workersOptions)
    : BackgroundService
{
    private readonly int _delay = workersOptions.Value.HistorySynchronizationDelayMilliseconds;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await slimDataStatus.WaitForReadyAsync();
        while (stoppingToken.IsCancellationRequested == false)
        {
            try
            {
                await Task.Delay(_delay, stoppingToken);

                var functions = replicasService.Deployments.Functions;
                if (functions.Count == 0) continue;
                var names = functions.Select(static f => f.Deployment).ToArray();
                var ticks = await historyHttpDatabaseService.ReadActivityAsync(names, stoppingToken);
                List<Task>? writes = null;
                for (int i = 0; i < names.Length; i++)
                {
                    string name = names[i];
                    long ticksInDatabase = ticks[i];
                    bool isDatabaseTicksUpdated = false;
                    var nowTicks = DateTime.UtcNow.Ticks;
                    historyHttpMemoryService.RefreshActiveCall(name, nowTicks);
                    long observed = historyHttpMemoryService.GetTicksLastCall(name);
                    long ticksMemory = observed;
                    if (ticksInDatabase > nowTicks)
                    {
                        logger.LogHistorySynchronizationWorkerTicksInDatabaseIsSuperiorToNow(TimeSpan.FromTicks(ticksInDatabase - nowTicks), name);
                        ticksInDatabase = nowTicks;
                        isDatabaseTicksUpdated = true;
                    }
                    if (ticksMemory > nowTicks)
                    {
                        logger.LogHistorySynchronizationWorkerTicksMemoryIsSuperiorToNow(TimeSpan.FromTicks(ticksMemory - nowTicks), name);
                        ticksMemory = nowTicks;
                    }

                    if (ticksInDatabase > ticksMemory || isDatabaseTicksUpdated)
                    {
                        logger.LogHistorySynchronizationWorkerSynchronizingHistoryForToFrom(name, ticksInDatabase);
                        historyHttpMemoryService.MergeObservation(name, observed, ticksInDatabase);
                    }
                    else if (ticksInDatabase < ticksMemory)
                    {
                        logger.LogHistorySynchronizationWorkerSynchronizingHistoryForToFrom2(name, ticksMemory);
                        (writes ??= []).Add(historyHttpDatabaseService.SetTickLastCallAsync(name, ticksMemory));
                        if (writes.Count == 128)
                        {
                            await Task.WhenAll(writes);
                            writes.Clear();
                        }
                    }
                }
                if (writes is { Count: > 0 }) await Task.WhenAll(writes);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                logger.LogGlobalErrorInHistorySynchronizationWorker(e);
            }
        }
    }
}
