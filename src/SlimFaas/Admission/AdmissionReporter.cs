namespace SlimFaas;

// A single in-flight exchange per follower. Recompute absolute values after
// every acknowledgement so a slow leader cannot accumulate an event backlog.
internal sealed class AdmissionReporter
{
    private readonly Dictionary<string, HttpDemand> _sent = new(StringComparer.Ordinal);
    private readonly long _incarnation = DateTime.UtcNow.Ticks;
    private long _sequence;
    private long _cursor;
    private long _reconcileAt;
    private int _idleMs = 100;

    internal void Reset()
    {
        _cursor = 0;
        _reconcileAt = 0;
        _sent.Clear();
    }

    internal AdmissionReport Next(AdmissionState state, HistoryHttpMemoryService history, string node, long term)
    {
        long now = state.Now;
        bool reset = now >= _reconcileAt;
        if (reset)
        {
            _sent.Clear();
            _cursor = 0;
            _reconcileAt = now + 10000;
        }
        var changes = new Dictionary<string, HttpDemand>(StringComparer.Ordinal);
        bool more = false;
        foreach (var (function, load) in state.Loads)
        {
            var value = load.Snapshot();
            long ticks = history.GetTicksLastCall(function);
            if (ticks > state.Clock.GetUtcNow().Ticks - 3 * TimeSpan.TicksPerSecond)
                value = value with { RecentTicks = ticks };
            if (_sent.TryGetValue(function, out var sent) ? value == sent : value.Total == 0 && value.RecentTicks == 0)
                continue;
            if (changes.Count == AdmissionReport.Limit)
            {
                more = true;
                break;
            }
            changes.Add(function, value);
        }
        return new(node, changes, term, _cursor, _incarnation, ++_sequence, now, reset, more);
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
