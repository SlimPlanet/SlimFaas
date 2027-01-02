namespace SlimData;

// Observational only. The serializer never uses these fields to choose a writer.
internal sealed class SnapshotMeasurement(Stream stream)
{
    private long _largest;
    internal long LargestQueueOffset { get; private set; } = -1;
    internal long StartMilliseconds { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal long SerializeTicks { get; set; }
    internal long FlushTicks { get; set; }

    internal void ObserveQueue(long bytes)
    {
        if (bytes <= _largest) return;
        _largest = bytes;
        LargestQueueOffset = stream.Position;
    }
}
