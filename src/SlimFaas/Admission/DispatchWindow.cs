namespace SlimFaas;

// One ring per routed pod incarnation, independent of request volume. Never retain
// request data. Each bucket covers one UTC second, including the current second.
internal sealed class DispatchWindow(TimeProvider clock)
{
    internal const int Seconds = 30;
    private readonly Lock _gate = new();
    private readonly (long Second, long Count)[] _buckets = new (long, long)[Seconds];

    internal long Record()
    {
        lock (_gate)
        {
            long second = clock.GetUtcNow().ToUnixTimeSeconds();
            ref var bucket = ref _buckets[(int)((ulong)second % Seconds)];
            if (bucket.Second != second) bucket = (second, 0);
            bucket.Count++;
            return second;
        }
    }

    // HTTP/2 discovery can prove the request was never sent. Do not decrement
    // a newer bucket if the discovery wait outlived the observation window.
    internal void Undo(long second)
    {
        lock (_gate)
        {
            ref var bucket = ref _buckets[(int)((ulong)second % Seconds)];
            if (bucket.Second == second) bucket.Count--;
        }
    }

    internal long Count(long nowMs)
    {
        long second = nowMs / 1000;
        long total = 0;
        lock (_gate)
            foreach (var bucket in _buckets)
                if (bucket.Second <= second && second - bucket.Second < Seconds) total += bucket.Count;
        return total;
    }
}
