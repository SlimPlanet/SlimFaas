using System.Diagnostics.Metrics;
using MemoryPack;

namespace SlimFaas;

internal static class ActivityTelemetry
{
    internal const string Name = "SlimFaas.Activity";
    private static readonly Meter Meter = new(Name);
    internal static readonly Histogram<double> Barrier = Meter.CreateHistogram<double>("read_barrier", "ms");
    internal static readonly Counter<long> Keys = Meter.CreateCounter<long>("keys");
    internal static readonly Counter<long> PeerChecks = Meter.CreateCounter<long>("peer_checks");
    internal static readonly Counter<long> Writes = Meter.CreateCounter<long>("checkpoints");
}

internal interface IActivityReader
{
    Task<long[]> ReadActivityAsync(IReadOnlyList<string> functions, CancellationToken token);
}

public class HistoryHttpDatabaseService(IDatabaseService databaseService)
{

    const long ThirtyDaysInMilliseconds = 2592000000;
    public async Task<long> GetTicksLastCallAsync(string functionName)
    {
        byte[]? result = await databaseService.GetAsync($"TicksLastCall:{functionName}");
        return result != null ? MemoryPackSerializer.Deserialize<long>(result) : 0;
    }

    internal async Task<long[]> ReadActivityAsync(IReadOnlyList<string> names, CancellationToken token)
    {
        if (databaseService is IActivityReader reader)
            return await reader.ReadActivityAsync(names, token);
        var ticks = new long[names.Count];
        for (int i = 0; i < names.Count; i++)
            ticks[i] = await GetTicksLastCallAsync(names[i]).WaitAsync(token);
        return ticks;
    }

    public async Task SetTickLastCallAsync(string functionName, long ticks)
    {
        await databaseService.SetAsync($"TicksLastCall:{functionName}", MemoryPackSerializer.Serialize(ticks), ThirtyDaysInMilliseconds);
        ActivityTelemetry.Writes.Add(1);
    }
}
