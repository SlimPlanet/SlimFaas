using System.Collections.Concurrent;
using System.Net.Sockets;

namespace SlimData;

/// <summary>Separate instances hold function-name decisions and SlimData peer decisions.</summary>
internal sealed class H2cProtocolCache
{
    internal sealed record Observation(bool? Http2, long Timestamp);
    private readonly ConcurrentDictionary<string, Task<Observation>> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly Func<string, int, CancellationToken, Task<bool?>> _probe;
    private long _lastSweep;
    private int _probing;

    internal bool CanWarm(string key) => !_entries.ContainsKey(key) && Volatile.Read(ref _probing) < 16;

    internal void Remove(string key) => _entries.TryRemove(key, out _);

    public H2cProtocolCache() : this(TimeProvider.System, H2cProbe.DetectAsync) { }

    internal H2cProtocolCache(TimeProvider clock, Func<string, int, CancellationToken, Task<bool?>> probe)
    {
        _clock = clock;
        _probe = probe;
        _lastSweep = clock.GetTimestamp();
    }

    // Only the wait belongs to the caller. Cancelling one stream must not cancel discovery for other streams.
    internal Task<Observation> Resolve(string key, Uri destination)
    {
        if (_entries.TryGetValue(key, out Task<Observation>? current) && IsCurrent(current)) return current;
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out current) && IsCurrent(current)) return current;
            if (_clock.GetElapsedTime(_lastSweep) >= TimeSpan.FromMinutes(1))
            {
                foreach (KeyValuePair<string, Task<Observation>> item in _entries.Where(entry => !IsCurrent(entry.Value)))
                    _entries.TryRemove(item);
                _lastSweep = _clock.GetTimestamp();
            }
            Task<Observation> probe = ProbeAsync(destination);
            _entries[key] = probe;
            return probe;
        }
    }

    private bool IsCurrent(Task<Observation> task)
    {
        if (!task.IsCompleted) return true;
        if (!task.IsCompletedSuccessfully) return false;
        Observation result = task.Result;
        return _clock.GetElapsedTime(result.Timestamp) <
               (result.Http2.HasValue ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(5));
    }

    private async Task<Observation> ProbeAsync(Uri destination)
    {
        Interlocked.Increment(ref _probing);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            bool? http2 = await _probe(destination.IdnHost, destination.Port, timeout.Token).ConfigureAwait(false);
            return new Observation(http2, _clock.GetTimestamp());
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            // A timeout or reset is inconclusive. Use HTTP/1.1 provisionally and recheck soon.
            return new Observation(null, _clock.GetTimestamp());
        }
        finally { Interlocked.Decrement(ref _probing); }
    }

    internal void Forget(string key, Task<Observation> observed) =>
        _entries.TryRemove(new KeyValuePair<string, Task<Observation>>(key, observed));

    internal void ConfirmHttp11(string key, Task<Observation> observed) =>
        _entries.TryUpdate(key, Task.FromResult(new Observation(false, _clock.GetTimestamp())), observed);
}
