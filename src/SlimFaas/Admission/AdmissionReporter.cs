namespace SlimFaas;

// One in-flight page per follower. Finish one finite set of absolute changes
// before recomputing deltas, so hot functions cannot starve the tail.
internal sealed class AdmissionReporter
{
    private readonly Dictionary<string, HttpDemand> _sent = new(StringComparer.Ordinal);
    private readonly Queue<KeyValuePair<string, HttpDemand>> _pending = new();
    private readonly long _incarnation = DateTime.UtcNow.Ticks;
    private long _sequence;
    private long _cursor;
    private long _reconcileAt;
    private int _idleMs = 100;

    internal void Reset()
    {
        _cursor = 0;
        _reconcileAt = 0;
        _pending.Clear();
        _sent.Clear();
    }

    internal AdmissionReport Next(AdmissionState state, HistoryHttpMemoryService history, string node, long term)
    {
        long now = state.Now;
        bool reset = _pending.Count == 0 && now >= _reconcileAt;
        if (reset)
        {
            _sent.Clear();
            _cursor = 0;
            _reconcileAt = now + 10000;
        }
        if (_pending.Count == 0)
        {
            long recent = state.Clock.GetUtcNow().Ticks - 3 * TimeSpan.TicksPerSecond;
            foreach (var (function, load) in state.Loads)
            {
                var value = load.Snapshot();
                long ticks = history.GetTicksLastCall(function);
                if (ticks > recent) value = value with { RecentTicks = ticks };
                if (_sent.TryGetValue(function, out var sent) ? value != sent : value.Total != 0 || value.RecentTicks != 0)
                    _pending.Enqueue(new(function, value));
            }
        }
        var changes = new Dictionary<string, HttpDemand>(Math.Min(AdmissionReport.Limit, _pending.Count), StringComparer.Ordinal);
        while (changes.Count < AdmissionReport.Limit && _pending.TryDequeue(out var pair))
            changes.Add(pair.Key, pair.Value);
        return new(node, changes, term, _cursor, _incarnation, ++_sequence, now, reset, _pending.Count > 0);
    }

    internal int Accept(AdmissionReport sent, AdmissionSnapshot received)
    {
        foreach (var (name, value) in sent.Demand) _sent[name] = value;
        _cursor = received.Cursor;
        if (sent.More || received.More) return 1;
        if (sent.Demand.Count > 0 || received.Samples.Length > 0)
            return _idleMs = 100;
        return _idleMs = Math.Min(500, _idleMs * 2);
    }
}
