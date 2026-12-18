namespace SlimFaas;

// One in-flight page per follower. Finish one finite set of absolute changes
// before recomputing deltas, so hot functions cannot starve the tail.
internal sealed class AdmissionReporter
{
    private readonly Dictionary<string, HttpDemand> _sent = new(StringComparer.Ordinal);
    private readonly Queue<string> _pending = new();
    private long _scanStarted;
    private bool _reconciling;
    private bool _samplesPending;
    private readonly long _incarnation = DateTime.UtcNow.Ticks;
    private long _sequence;
    private long _cursor;
    private long _reconcileAt;
    private int _idleMs = 100;

    internal void Reset()
    {
        _cursor = 0;
        _reconcileAt = 0;
        _reconciling = false;
        _samplesPending = false;
        _pending.Clear();
        _sent.Clear();
    }

    internal AdmissionReport Next(AdmissionState state, HistoryHttpMemoryService history, string node, long term,
        string? gatewayUid = null)
    {
        long now = state.Now;
        bool reset = !_reconciling && _pending.Count == 0 && now >= _reconcileAt;
        if (reset)
        {
            _sent.Clear();
            if (!_samplesPending) _cursor = 0;
            _reconciling = true;
        }
        long recent = state.Clock.GetUtcNow().Ticks - AdmissionState.LifetimeMs * TimeSpan.TicksPerMillisecond;
        HttpDemand Read(string name, FunctionLoad load)
        {
            var value = load.Snapshot();
            long ticks = history.GetTicksLastCall(name);
            return ticks > recent ? value with { RecentTicks = ticks } : value;
        }

        if (_pending.Count == 0)
        {
            _scanStarted = now;
            foreach (var (function, load) in state.Loads)
            {
                var value = Read(function, load);
                if (_sent.TryGetValue(function, out var sent) ? value != sent : value.Total != 0 || value.RecentTicks != 0)
                    _pending.Enqueue(function);
            }
        }
        // Keep the order finite, but observe each page at send time. An unusually
        // slow pass needs a fresh delta scan before the leader may scale down.
        var changes = new Dictionary<string, HttpDemand>(Math.Min(AdmissionReport.Limit, _pending.Count), StringComparer.Ordinal);
        while (changes.Count < AdmissionReport.Limit && _pending.TryDequeue(out var name))
            changes.Add(name, Read(name, state.Load(name)));
        bool more = _pending.Count > 0 || now - _scanStarted >= AdmissionState.LifetimeMs;
        return new(node, changes, term, _cursor, _incarnation, ++_sequence, now, reset, more, _scanStarted, gatewayUid);
    }

    internal int Accept(AdmissionReport sent, AdmissionSnapshot received)
    {
        foreach (var (name, value) in sent.Demand) _sent[name] = value;
        _cursor = received.Cursor;
        _samplesPending = received.More;
        if (!sent.More && _reconciling)
        {
            _reconciling = false;
            _reconcileAt = sent.ObservedMs + 10000;
        }
        if (sent.More || received.More) return 1;
        if (sent.Demand.Count > 0 || received.Samples.Length > 0)
            return _idleMs = 100;
        return _idleMs = Math.Min(500, _idleMs * 2);
    }
}
