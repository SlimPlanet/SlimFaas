using System.Collections.Immutable;

namespace SlimData.Commands;


public record struct SlimDataPayload
{
    public ImmutableDictionary<string, ReadOnlyMemory<byte>> KeyValues { get; set; }
    
    internal ImmutableDictionary<string, IndexedQueue>? Indexes { get; set; }
    internal readonly IndexedQueue Queue(string key) => Indexes?.GetValueOrDefault(key) ?? IndexedQueue.Empty;

    public ImmutableDictionary<string, ImmutableArray<QueueElement>> Queues
    {
        readonly get => IndexedQueue.Export(Indexes ?? ImmutableDictionary<string, IndexedQueue>.Empty);
        set => Indexes = IndexedQueue.Restore(value, KeyValues, Hashsets);
    }
    public ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>> Hashsets { get; set; }
    
}

