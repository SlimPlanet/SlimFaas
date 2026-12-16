using System.Collections.Immutable;

namespace SlimData;

// Ordinals are local to a snapshot. Rebuilding them in FIFO order leaves all
// replicated decisions unchanged. Never mutate a published element or attempt.
internal sealed class IndexedQueue
{
    internal static readonly IndexedQueue Empty = new();
    private ImmutableSortedDictionary<long, QueueElement> _items = ImmutableSortedDictionary<long, QueueElement>.Empty;
    private ImmutableDictionary<string, long> _ids = ImmutableDictionary<string, long>.Empty;
    private ImmutableSortedSet<long> _ready = [];
    private ImmutableSortedSet<long> _active = [];
    private ImmutableSortedSet<long> _finished = [];
    private ImmutableSortedSet<(long At, long Ordinal)> _timeouts = [];
    // When no returns are protected, share the original timeout tree.
    private ImmutableSortedSet<(long At, long Ordinal)>? _sweepable;
    private ImmutableSortedSet<(long At, string Id)> _protected = ImmutableSortedSet.Create<(long At, string Id)>(
        Comparer<(long At, string Id)>.Create(static (x, y) => x.At == y.At
            ? string.CompareOrdinal(x.Id, y.Id) : x.At.CompareTo(y.At)));
    private ImmutableSortedSet<(long At, long Ordinal)> _retries = [];
    private ImmutableDictionary<string, int> _transactions = ImmutableDictionary<string, int>.Empty;
    private ImmutableDictionary<string, int> _pods = ImmutableDictionary<string, int>.Empty;
    private long _next;
    private long _promotedThrough = long.MinValue;
    internal long Bytes { get; private set; }
    internal int Count => _items.Count;
    internal IEnumerable<QueueElement> Items => _items.Values;
    internal IEnumerable<QueueElement> Active => _active.Select(i => _items[i]);
    internal IEnumerable<QueueElement> Finished => _finished.Select(i => _items[i]);
    internal bool HasExpired(long now) => !_timeouts.IsEmpty && _timeouts.Min.At <= now;
    internal IEnumerable<QueueElement> Expired(long now, bool includeProtected = true)
    {
        foreach (var (at, i) in includeProtected ? _timeouts : _sweepable ?? _timeouts)
        {
            if (at > now) yield break;
            yield return _items[i];
        }
    }

    internal IndexedQueue Protect(string id)
    {
        long i = _ids[id];
        var item = _items[i];
        long deadline = item.GetLastRetryTimeTicks() + item.HttpTimeoutTicks;
        var copy = (IndexedQueue)MemberwiseClone();
        copy._protected = _protected.Add((deadline, id));
        copy._sweepable = (_sweepable ?? _timeouts).Remove((deadline, i));
        return copy;
    }

    internal IndexedQueue Release(QueueElement item)
    {
        long deadline = item.GetLastRetryTimeTicks() + item.HttpTimeoutTicks;
        if (!_protected.Contains((deadline, item.Id))) return this;
        var copy = (IndexedQueue)MemberwiseClone();
        copy._protected = _protected.Remove((deadline, item.Id));
        copy._sweepable = copy._protected.IsEmpty ? null : _sweepable!.Add((deadline, _ids[item.Id]));
        return copy;
    }

    internal int QuarantinedCount(long now)
    {
        if (_protected.IsEmpty || now < _protected.Min.At) return 0;
        if (now >= _protected.Max.At) return _protected.Count;
        int index = _protected.IndexOf((now + 1, ""));
        return index < 0 ? ~index : index;
    }

    internal IEnumerable<QueueElement> Quarantined(long now, (long At, string Id)? after, int limit)
    {
        int end = QuarantinedCount(now);
        int index = after is { } cursor ? _protected.IndexOf(cursor) : -1;
        int start = index < 0 ? ~index : index + 1;
        for (int i = start; i < end && i - start < limit; i++)
            yield return Find(_protected[i].Id)!;
    }

    // A removed cursor resumes at the insertion point. Ordinals disambiguate equal deadlines.
    internal List<QueueElement> ExpiredPage(long now, ref (long At, long Ordinal)? after, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        int start = 0;
        if (after is { } cursor)
        {
            int index = _timeouts.IndexOf(cursor);
            start = index < 0 ? ~index : index + 1;
        }
        List<QueueElement> page = new(limit);
        int i = start;
        while (i < _timeouts.Count && _timeouts[i].At <= now && page.Count < limit)
            page.Add(_items[_timeouts[i++].Ordinal]);
        after = i < _timeouts.Count && _timeouts[i].At <= now ? _timeouts[i - 1] : null;
        return page;
    }

    internal QueueElement? Find(string id) => _ids.TryGetValue(id, out long i) ? _items[i] : null;
    internal bool HasTransaction(string id) => _transactions.ContainsKey(id);
    internal int Running(long now, string? pod = null)
    {
        int count = pod is null ? _active.Count : _pods.GetValueOrDefault(pod);
        foreach (var item in Expired(now))
            if (pod is null || item.GetLastReservedIp() == pod) count--;
        return count;
    }

    internal (int Available, int Waiting) Counts(long now, HttpBudget? protectedBudget = null)
    {
        // Retry delays are inclusive. Account for a wall clock moving backwards
        // without changing the state machine from a local read.
        int due = _retries.IndexOf((now, long.MinValue));
        if (due < 0) due = ~due;
        int available = _ready.Count + due;
        int waiting = _retries.Count - due;
        if (now < _promotedThrough)
            foreach (long i in _ready)
                if (_items[i].IsWaitingForRetry(now)) { available--; waiting++; }
        foreach (var item in Expired(now))
        {
            if (HttpAdmissionStore.PendingReturn(protectedBudget, item.Id)) continue;
            var state = item.GetState(now);
            if (state == QueueElementState.Available) available++;
            if (state == QueueElementState.WaitingForRetry) waiting++;
        }
        return (available, waiting);
    }

    internal IndexedQueue Promote(long now)
    {
        if (_retries.IsEmpty || _retries.Min.At >= now) return this;
        var copy = (IndexedQueue)MemberwiseClone();
        foreach (var pair in _retries)
        {
            if (pair.At >= now) break;
            copy._promotedThrough = Math.Max(copy._promotedThrough, pair.At + 1);
            copy._ready = copy._ready.Add(pair.Ordinal);
            copy._retries = copy._retries.Remove(pair);
        }
        return copy;
    }

    internal IEnumerable<QueueElement> Ready(long now, int maximum)
    {
        if (maximum <= 0) yield break;
        foreach (long i in _ready)
        {
            var item = _items[i];
            if (now < _promotedThrough && item.IsWaitingForRetry(now)) continue;
            yield return item;
            if (--maximum == 0) yield break;
        }
    }

    internal IndexedQueue Set(QueueElement item)
    {
        var copy = (IndexedQueue)MemberwiseClone();
        if (_ids.TryGetValue(item.Id, out long i))
            copy.Index(i, _items[i], false);
        else
        {
            i = copy._next++;
            copy._ids = _ids.Add(item.Id, i);
        }
        copy._items = _items.SetItem(i, item);
        copy.Index(i, item, true);
        return copy;
    }

    internal IndexedQueue Remove(string id)
    {
        if (!_ids.TryGetValue(id, out long i)) return this;
        var copy = (IndexedQueue)MemberwiseClone();
        copy.Index(i, _items[i], false);
        copy._items = _items.Remove(i);
        copy._ids = _ids.Remove(id);
        return copy;
    }

    private static void CountKey(ref ImmutableDictionary<string, int> index, string key, bool add)
    {
        int count = index.GetValueOrDefault(key) + (add ? 1 : -1);
        index = count == 0 ? index.Remove(key) : index.SetItem(key, count);
    }

    private void Index(long i, QueueElement item, bool add)
    {
        Bytes += add ? item.Value.Length : -item.Value.Length;
        int tries = item.NumberOfTries();
        if (tries == 0)
        {
            _ready = add ? _ready.Add(i) : _ready.Remove(i);
            return;
        }
        var last = item.RetryQueueElements[^1];
        CountKey(ref _transactions, last.IdTransaction, add);
        if (last.EndTimeStamp == 0)
        {
            CountKey(ref _pods, item.GetLastReservedIp(), add);
            _active = add ? _active.Add(i) : _active.Remove(i);
            var timeout = (last.StartTimeStamp + item.HttpTimeoutTicks, i);
            _timeouts = add ? _timeouts.Add(timeout) : _timeouts.Remove(timeout);
            if (_sweepable is not null)
            {
                if (!add) _protected = _protected.Remove((timeout.Item1, item.Id));
                _sweepable = _protected.IsEmpty ? null : add ? _sweepable.Add(timeout) : _sweepable.Remove(timeout);
            }
        }
        else if (item.IsFinished(last.EndTimeStamp))
            _finished = add ? _finished.Add(i) : _finished.Remove(i);
        else
        {
            var retry = (last.EndTimeStamp + item.TimeoutRetriesSeconds[tries - 1] * TimeSpan.TicksPerSecond, i);
            if (!add) _ready = _ready.Remove(i);
            _retries = add ? _retries.Add(retry) : _retries.Remove(retry);
        }
    }

    internal static IndexedQueue Restore(ImmutableArray<QueueElement> items)
    {
        var result = Empty;
        if (!items.IsDefault)
            foreach (var item in items) result = result.Set(item);
        return result;
    }

    internal static ImmutableDictionary<string, IndexedQueue> Restore(
        ImmutableDictionary<string, ImmutableArray<QueueElement>> queues,
        ImmutableDictionary<string, ReadOnlyMemory<byte>>? values) =>
        queues.ToImmutableDictionary(p => p.Key, p =>
        {
            var queue = Restore(p.Value);
            if (values is not null && p.Key.StartsWith("Queue:", StringComparison.Ordinal) &&
                values.TryGetValue(HttpAdmissionStore.Prefix + p.Key["Queue:".Length..], out var bytes))
            {
                var budget = MemoryPackPayload.Deserialize<HttpBudget>(bytes.Span);
                foreach (var item in queue.Active)
                    if (HttpAdmissionStore.PendingReturn(budget, item.Id)) queue = queue.Protect(item.Id);
            }
            return queue;
        }, queues.KeyComparer);

    internal static ImmutableDictionary<string, ImmutableArray<QueueElement>> Export(
        ImmutableDictionary<string, IndexedQueue> queues) =>
        queues.ToImmutableDictionary(p => p.Key, p => p.Value.Items.ToImmutableArray(), queues.KeyComparer);
}
