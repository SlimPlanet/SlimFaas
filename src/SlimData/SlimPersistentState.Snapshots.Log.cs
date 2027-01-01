namespace SlimData;

internal static partial class SlimPersistentStateSnapshotsLog
{
    [LoggerMessage(Level = LogLevel.Information,
        Message = "SnapshotPathV1 {EpochMs} {Pid} {Index} {Term} {Requested} {Actual} {Choice} {Outcome} {Attempted} {Cloned} {Compared} {Reused} {ComparedBlocks} {ReusedBlocks} {WrittenBlocks}")]
    internal static partial void LogBenchmarkPublication(this ILogger logger, long epochMs, int pid,
        long index, long term, int requested, int actual, SnapshotReusePolicy.Choice choice,
        SnapshotReusePolicy.Outcome outcome, bool attempted, bool cloned, long compared, long reused,
        long comparedBlocks, long reusedBlocks, long writtenBlocks);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "SnapshotCostV1 {Pid} {Index} {StartMilliseconds} {SerializeTicks} {FlushTicks} {PublishTicks} {Offset} {Bytes}")]
    internal static partial void LogSnapshotMeasurement(this ILogger logger, int pid, long index,
        long startMilliseconds, long serializeTicks, long flushTicks, long publishTicks, long offset, long bytes);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Retained truncated SlimData snapshot {SnapshotFile} at index {Index}; trying an older complete snapshot.")]
    internal static partial void LogTruncatedSnapshotRetained(
        this ILogger logger, Exception exception, string snapshotFile, long index);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Snapshot creation failed before shutdown; its temporary copy was not published and the retained WAL remains authoritative.")]
    internal static partial void LogSnapshotCreationFailedDuringShutdown(this ILogger logger, Exception exception);
}
