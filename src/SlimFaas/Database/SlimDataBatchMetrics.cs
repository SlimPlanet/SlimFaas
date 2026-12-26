using SlimData;
using SlimFaas.Options;

namespace SlimFaas.Database;

/// <summary>Local mutation gauges, summed across partitions without exposing queue labels.</summary>
public sealed record SlimDataBatchSummary(
    string Mode, int PartitionCount, double RequestsPerSecond,
    bool FastPathEnabled, bool FastPathActive, double DelayMs, double CoalesceMs,
    int QueueItems, long QueueBytes)
{
    internal static SlimDataBatchSummary From(SlimDataBatchMode mode, bool fastPathEnabled,
        SlimDataBatchLoadSnapshot load, IReadOnlyList<AdaptiveBatchQueueStatistics> queues) =>
        new(mode.ToString(), queues.Count, load.RequestsPerSecond,
            fastPathEnabled, fastPathEnabled && load.Level == SlimDataBatchLoadLevel.Low,
            load.Timing.Delay.TotalMilliseconds, load.Timing.CoalesceWindow.TotalMilliseconds,
            queues.Sum(static q => q.Items), queues.Sum(static q => q.Bytes));
}

/// <summary>Reuse the diagnostics worker's sample. Opening a dashboard never advances the load controller.</summary>
public sealed class SlimDataBatchMetrics(TimeProvider? timeProvider = null)
{
    private sealed record Sample(long Timestamp, SlimDataBatchSummary Summary);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private Sample? _sample;

    internal void Publish(SlimDataBatchSummary summary) =>
        Volatile.Write(ref _sample, new Sample(_clock.GetTimestamp(), summary));

    internal SlimDataBatchSummary? Latest()
    {
        var sample = Volatile.Read(ref _sample);
        // Suppress stale readings if the five-second diagnostics loop stops producing samples.
        return sample != null && _clock.GetElapsedTime(sample.Timestamp) < TimeSpan.FromSeconds(15)
            ? sample.Summary : null;
    }
}
