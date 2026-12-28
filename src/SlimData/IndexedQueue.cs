using System.Collections.Immutable;
using SlimData.Commands;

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
    private ImmutableDictionary<string, ImmutableSortedSet<long>> _transactions =
        ImmutableDictionary<string, ImmutableSortedSet<long>>.Empty;
    private ImmutableDictionary<string, ImmutableSortedSet<(long At, long Ordinal)>> _podTimeouts =
        ImmutableDictionary<string, ImmutableSortedSet<(long At, long Ordinal)>>.Empty;
    private Action? _onExpiryVisit;

    // Instrument only the isolated probe's snapshot and its descendants.
    internal IndexedQueue ObserveExpiryVisits(Action observer)
    {
        var copy = (IndexedQueue)MemberwiseClone();
        copy._onExpiryVisit = observer;
        return copy;
    }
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
            _onExpiryVisit?.Invoke();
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
    internal IEnumerable<QueueElement> Transaction(string id) =>
        _transactions.TryGetValue(id, out var positions) ? positions.Select(i => _items[i]) : [];

    internal IEnumerable<QueueElement> RunningItems(long now)
    {
        if (!HasExpired(now)) return Active;
        int count = Running(now);
        // Keep reservation order identical to FIFO even for different timeouts.
        return Enumerable.Range(_timeouts.Count - count, count).Select(i => _timeouts[i].Ordinal)
            .Order().Select(i => _items[i]);
    }

    internal int Running(long now, string? pod = null)
    {
        // The upper bound includes all ties at now. A backwards clock is a
        // new rank lookup, without promoting or removing any deadlines.
        var deadlines = pod is null ? _timeouts : _podTimeouts.GetValueOrDefault(pod);
        if (deadlines is null || deadlines.IsEmpty || deadlines.Max.At <= now) return 0;
        if (deadlines.Min.At > now) return deadlines.Count;
        int index = deadlines.IndexOf((now, long.MaxValue));
        return deadlines.Count - (index < 0 ? ~index : index + 1);
    }

    internal (int Available, int Waiting) Counts(long now, HttpBudget? protectedBudget = null, bool includeProtected = true)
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
        foreach (var item in Expired(now, includeProtected && protectedBudget is null))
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

    private static QueueElement NewMessage(SlimDataBatchOperation push) =>
        new(push.Value, push.ElementId, push.NowTicks, push.RetryTimeoutSeconds,
            push.Retries.ToImmutableArray(), [], push.HttpStatusRetries.ToImmutableHashSet());

    internal IndexedQueue Append(ReadOnlySpan<SlimDataBatchOperation> pushes)
    {
        if (pushes.Length == 1)
            return _ids.ContainsKey(pushes[0].ElementId) ? this : Set(NewMessage(pushes[0]));

        // Only new, never-attempted messages enter these three indexes.
        // Builders cannot escape the command or mutate an already published view.
        var ids = _ids.ToBuilder();
        var items = _items.ToBuilder();
        var ready = _ready.ToBuilder();
        var copy = (IndexedQueue)MemberwiseClone();
        SlimDataBatchOperation? previous = null;
        QueueElement? last = null;
        foreach (var push in pushes)
        {
            if (ids.ContainsKey(push.ElementId)) continue;
            // Reuse only immutable metadata from the last insertion in this run.
            var element = previous is not null && push.Retries.AsSpan().SequenceEqual(previous.Retries) &&
                          push.HttpStatusRetries.AsSpan().SequenceEqual(previous.HttpStatusRetries)
                ? new QueueElement(push.Value, push.ElementId, push.NowTicks, push.RetryTimeoutSeconds,
                    last!.TimeoutRetriesSeconds, [], last.HttpStatusRetries)
                : NewMessage(push);
            previous = push;
            last = element;
            long ordinal = copy._next++;
            ids.Add(element.Id, ordinal);
            items.Add(ordinal, element);
            ready.Add(ordinal);
            copy.Bytes += element.Value.Length;
        }
        if (copy._next == _next) return this;
        copy._ids = ids.ToImmutable();
        copy._items = items.ToImmutable();
        copy._ready = ready.ToImmutable();
        return copy;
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
        var positions = _transactions.GetValueOrDefault(last.IdTransaction) ?? [];
        positions = add ? positions.Add(i) : positions.Remove(i);
        _transactions = positions.IsEmpty ? _transactions.Remove(last.IdTransaction) :
            _transactions.SetItem(last.IdTransaction, positions);
        if (last.EndTimeStamp == 0)
        {
            _active = add ? _active.Add(i) : _active.Remove(i);
            var timeout = (last.StartTimeStamp + item.HttpTimeoutTicks, i);
            _timeouts = add ? _timeouts.Add(timeout) : _timeouts.Remove(timeout);
            string target = item.GetLastReservedIp();
            var deadlines = _podTimeouts.GetValueOrDefault(target) ?? [];
            deadlines = add ? deadlines.Add(timeout) : deadlines.Remove(timeout);
            _podTimeouts = deadlines.IsEmpty ? _podTimeouts.Remove(target) : _podTimeouts.SetItem(target, deadlines);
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
        ImmutableDictionary<string, ReadOnlyMemory<byte>>? values,
        ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>? tables) =>
        queues.ToImmutableDictionary(p => p.Key, p =>
        {
            var queue = Restore(p.Value);
            if (values is not null && p.Key.StartsWith("Queue:", StringComparison.Ordinal) &&
                values.TryGetValue(HttpAdmissionStore.Prefix + p.Key["Queue:".Length..], out var bytes))
            {
                var budget = MemoryPackPayload.Deserialize<HttpBudget>(bytes.Span)!;
                budget.Attach(new SlimDataPayload { Hashsets = tables! }, p.Key["Queue:".Length..]);
                foreach (var item in queue.Active)
                    if (HttpAdmissionStore.PendingReturn(budget, item.Id)) queue = queue.Protect(item.Id);
            }
            return queue;
        }, queues.KeyComparer);

    internal static ImmutableDictionary<string, ImmutableArray<QueueElement>> Export(
        ImmutableDictionary<string, IndexedQueue> queues) =>
        queues.ToImmutableDictionary(p => p.Key, p => p.Value.Items.ToImmutableArray(), queues.KeyComparer);
}
