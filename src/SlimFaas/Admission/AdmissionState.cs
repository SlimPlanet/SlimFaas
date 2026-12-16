using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.Metrics;
using System.Text.Json.Serialization;
using SlimData;
using SlimFaas.Kubernetes;
using SlimFaas.Workers;

namespace SlimFaas;

internal sealed record PodSample(string Function, string Incarnation, long Term, long Sequence,
    long TimestampMs, int IntervalMs, int? Capacity, bool? Eligible, bool Pressure)
{
    internal long ExpiresMs => TimestampMs + 2L * IntervalMs;
}

internal sealed record HttpDemand(int Waiting, int Executing, long RecentTicks = 0)
{
    internal long Total => (long)Waiting + Executing;
}

internal sealed record AdmissionReport(string Node, Dictionary<string, HttpDemand> Demand, long Term, long Cursor,
    long Incarnation, long Sequence, long ObservedMs, bool Reset, bool More = false)
{
    internal const int Limit = 128;
}

internal sealed record AdmissionSnapshot(long Term, long Cursor, PodSample[] Samples, long Ack, bool More = false);

[JsonSerializable(typeof(AdmissionReport))]
[JsonSerializable(typeof(AdmissionSnapshot))]
internal partial class AdmissionJson : JsonSerializerContext;

internal static class AdmissionTelemetry
{
    internal const string Name = "SlimFaas.Admission";
    private static readonly Meter Meter = new(Name);
    internal static readonly Histogram<double> Wait = Meter.CreateHistogram<double>("wait", "ms");
    internal static readonly Histogram<long> Age = Meter.CreateHistogram<long>("sample_age", "ms");
    internal static readonly Counter<long> Bytes = Meter.CreateCounter<long>("scrape_bytes", "By");
    internal static readonly Counter<long> PeerRequests = Meter.CreateCounter<long>("peer_requests");
    internal static readonly Counter<long> PeerBytes = Meter.CreateCounter<long>("peer_payload_bytes", "By");
    internal static readonly Counter<long> Rejections = Meter.CreateCounter<long>("rejections");
    internal static readonly Counter<long> Unexpected = Meter.CreateCounter<long>("uncertain");
}

public sealed class AdmissionState(TimeProvider? timeProvider = null)
{
    private readonly ConcurrentDictionary<string, FunctionLoad> _loads = new(StringComparer.Ordinal);
    private sealed record Peer(long Term, long Incarnation, long Sequence, long Seen, bool Complete,
        ImmutableDictionary<string, HttpDemand> Values);

    private readonly ConcurrentDictionary<string, Peer> _peers = new(StringComparer.Ordinal);
    private string[] _expected = [];
    private long _term;
    private const int LifetimeMs = 3000;
    internal bool Incomplete => _expected.Any(node => !_peers.TryGetValue(node, out var peer) ||
        peer.Term != _term || !peer.Complete || Now - peer.Seen >= LifetimeMs);
    internal IEnumerable<KeyValuePair<string, FunctionLoad>> Loads => _loads;
    private readonly ConcurrentDictionary<(string Function, string Pod), PodSample> _samples = new();
    private readonly ConcurrentDictionary<string, HttpDemand> _async = new(StringComparer.Ordinal);
    private long _sequence;
    internal TimeProvider Clock { get; } = timeProvider ?? TimeProvider.System;
    internal long Now => Clock.GetUtcNow().ToUnixTimeMilliseconds();
    internal SlimDataQueueSignal Changed { get; } = new(timeProvider);
    internal string Owner { get; } = Guid.NewGuid().ToString("N");
    internal FunctionLoad Load(string function) => _loads.GetOrAdd(function, static _ => new());
    private readonly Lock _publication = new();
    internal static string Identity(PodInformation pod) => pod.Uid ?? Proxy.RoutingTarget(pod);
    internal static bool Ready(PodInformation pod) => pod.Ready == true && !pod.IsTerminating &&
        (!string.IsNullOrEmpty(pod.EndpointUrl) || !string.IsNullOrEmpty(pod.Ip) && pod.Ports is { Count: > 0 });

    internal void UpdateQueue(string name, QueueDispatchState state) =>
        _async[name] = new(state.Available, state.Running);

    internal HttpDemand Demand(string name)
    {
        var local = Load(name).Snapshot();
        var queue = _async.GetValueOrDefault(name);
        int waiting = local.Waiting + (queue?.Waiting ?? 0);
        int running = local.Executing + (queue?.Executing ?? 0);
        long recent = 0;
        foreach (var peer in _peers.Values)
            if (peer.Term == _term && Now - peer.Seen < LifetimeMs && peer.Values.TryGetValue(name, out var remote))
            {
                waiting += remote.Waiting;
                running += remote.Executing;
                recent = Math.Max(recent, remote.RecentTicks);
            }
        return new(waiting, running, recent);
    }

    internal AdmissionSnapshot Exchange(AdmissionReport report, long term)
    {
        lock (_publication)
        {
            long now = Now;
            AdmissionSnapshot Reset() => new(term, 0, [], 0);
            if (report.Term != term || report.Sequence < 1 || report.Incarnation <= 0 ||
                report.ObservedMs > now + 1000 || report.ObservedMs <= now - LifetimeMs ||
                report.Demand.Count > AdmissionReport.Limit || term < _term)
                return Reset();

            _term = term;
            _peers.TryGetValue(report.Node, out var previous);
            if (previous is not null && previous.Term == term &&
                (previous.Incarnation > report.Incarnation ||
                 previous.Incarnation == report.Incarnation && previous.Sequence >= report.Sequence))
                return Reset();
            if (!report.Reset && (previous is null || previous.Term != term ||
                report.Incarnation != previous.Incarnation || report.Sequence != previous.Sequence + 1 ||
                now - previous.Seen >= LifetimeMs))
            {
                if (previous is not null) _peers[report.Node] = previous with { Complete = false };
                return Reset();
            }
            var values = report.Reset ? ImmutableDictionary<string, HttpDemand>.Empty : previous!.Values;
            foreach (var (name, value) in report.Demand)
                values = value.Total == 0 && value.RecentTicks == 0 ? values.Remove(name) : values.SetItem(name, value);
            _peers[report.Node] = new(term, report.Incarnation, report.Sequence,
                Math.Min(now, report.ObservedMs), !report.More, values);

            // There is one current sample per pod. Superseded sequence numbers
            // are intentionally absent. Only acknowledge the page actually sent.
            long cursor = report.Cursor;
            var page = _samples.Values.Where(s => s.Term == term && s.Sequence > cursor && s.ExpiresMs > now)
                .OrderBy(s => s.Sequence).Take(AdmissionReport.Limit + 1).ToArray();
            bool more = page.Length > AdmissionReport.Limit;
            if (more) Array.Resize(ref page, AdmissionReport.Limit);
            return new(term, page.Length == 0 ? cursor : page[^1].Sequence, page, report.Sequence, more);
        }
    }

    internal void Retain(DeploymentsInformations snapshot, long term, string self)
    {
        _term = term;
        _expected = snapshot.SlimFaas.Pods.Where(p => p.Name != self && !p.IsTerminating).Select(p => p.Name).ToArray();
        foreach (var key in _samples.Keys)
            if (_samples.TryGetValue(key, out var sample) &&
                (sample.Term != term || snapshot.FindFunction(key.Function)?.Pods.Any(p =>
                    p.Ready == true && Identity(p) == key.Pod) != true))
                _samples.TryRemove(new(key, sample));
        foreach (var (node, peer) in _peers)
            if (peer.Term != term || !_expected.Contains(node)) _peers.TryRemove(new(node, peer));
        foreach (string key in _loads.Keys)
            if (snapshot.FindFunction(key) is null && _loads[key].Snapshot().Total == 0) _loads.TryRemove(key, out _);
    }

    internal bool PublishLocal(PodSample sample)
    {
        lock (_publication) return Publish(sample with { Sequence = ++_sequence });
    }

    internal bool Publish(PodSample sample)
    {
        var key = (sample.Function, sample.Incarnation);
        while (true)
        {
            if (_samples.TryGetValue(key, out var old))
            {
                if (old.Term > sample.Term || old.Term == sample.Term && old.Sequence >= sample.Sequence)
                    return false;
                if (!_samples.TryUpdate(key, sample, old)) continue;
            }
            else if (!_samples.TryAdd(key, sample)) continue;
            Changed.Pulse();
            return true;
        }
    }

    internal PodSample? Sample(string name, string uid) =>
        _samples.TryGetValue((name, uid), out var sample) && Now >= sample.TimestampMs && Now < sample.ExpiresMs
            ? sample : null;

    internal int Limit(DeploymentInformation f, PodInformation pod, bool asyncPath, out PodSample? sample)
    {
        sample = null;
        int limit = f.NumberParallelRequestPerPod;
        if (f.Admission is not { } config || !config.UsesRules(asyncPath) && !config.UsesCapacity(asyncPath))
            return limit;
        sample = Sample(f.Deployment, Identity(pod));
        if (sample is null || config.UsesRules(asyncPath) && sample.Eligible != true) return 0;
        return config.UsesCapacity(asyncPath) ? Math.Min(sample.Capacity ?? 0, limit) : limit;
    }
}

internal sealed class FunctionLoad
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _active = new(StringComparer.Ordinal);
    private int _waiting;
    private int _executing;
    private int _cursor;
    private int _claiming;

    internal HttpDemand Snapshot() { lock (_gate) return new(_waiting, _executing - _claiming); }
    internal bool TryWait(int maximum)
    {
        lock (_gate)
        {
            if (_waiting >= maximum) return false;
            _waiting++;
            return true;
        }
    }
    internal void Confirm()
    {
        lock (_gate)
        {
            _claiming--;
            _waiting--;
        }
    }
    internal void StopWaiting() { lock (_gate) _waiting--; }

    internal PodInformation? TryStart(DeploymentInformation f, AdmissionState state,
        Func<PodInformation, bool>? eligible = null, bool waiting = false)
    {
        lock (_gate)
        {
            if (!f.EndpointReady || f.Pods.Count == 0 || _executing >= f.NumberParallelRequest) return null;
            PodInformation? selected = null;
            int least = int.MaxValue;
            for (int i = 0; i < f.Pods.Count; i++)
            {
                int index = (i + _cursor) % f.Pods.Count;
                var pod = f.Pods[index];
                if (!AdmissionState.Ready(pod)) continue;
                int count = _active.GetValueOrDefault(AdmissionState.Identity(pod));
                if (count >= least || count >= state.Limit(f, pod, false, out _) ||
                    eligible is not null && !eligible(pod)) continue;
                selected = pod;
                least = count;
            }
            if (selected is null) return null;
            _cursor = (_cursor + 1) % f.Pods.Count;
            _active[AdmissionState.Identity(selected)] = least + 1;
            _executing++;
            if (waiting) _claiming++;
            return selected;
        }
    }

    internal void StartDefault()
    {
        lock (_gate)
        {
            _active[string.Empty] = _active.GetValueOrDefault(string.Empty) + 1;
            _executing++;
        }
    }

    internal void Finish(string uid, bool waiting = false)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(uid, out int count)) return;
            if (count == 1) _active.Remove(uid);
            else _active[uid] = count - 1;
            _executing--;
            if (waiting) _claiming--;
        }
    }
}

// One evaluator per incarnation. Fast admission samples never enter the scaler's
// shared history, which has second resolution and a different retention policy.
internal sealed class PodEvaluator
{
    private readonly bool[] _blocked;
    private readonly CompiledPromQlQuery? _capacity;
    private readonly CompiledPromQlQuery[] _queries;
    private readonly RequestedMetricsRegistry _registry = new();
    private readonly SharedAdmission _shared;

    internal PodEvaluator(SharedAdmission policy)
    {
        _shared = policy;
        var registry = _registry;
        if (policy.MaxConcurrencyQuery is { } query)
        {
            registry.RegisterFromQuery(query);
            _capacity = PromQlQueryCompiler.Compile(query);
        }
        foreach (var rule in policy.Rules) registry.RegisterFromQuery(rule.Query);
        _queries = policy.Rules.Select(r => PromQlQueryCompiler.Compile(r.Query)).ToArray();
        _blocked = new bool[_queries.Length];
        // An unknown previous state cannot reopen a pod in the hysteresis band.
        Array.Fill(_blocked, true);
    }

    internal PodSample Evaluate(string function, string uid, long term, long sequence, long timestampMs,
        int intervalMs, IReadOnlyDictionary<string, double> metrics)
    {
        long seconds = timestampMs / 1000;
        // A missing series must never be supplied by an earlier scrape.
        // Label sets can change twice within one second. A second-resolution
        // history would retain disappeared series for the rest of that second.
        var store = new InMemoryMetricsStore(_registry, maxPointsPerSeries: 1);
        store.Add(seconds, function, uid, metrics);
        var evaluator = new PromQlMiniEvaluator(store);
        double? Value(CompiledPromQlQuery query)
        {
            if (query.ReferencedMetricNames.Any(name => !metrics.Keys.Any(key => key == name ||
                    key.StartsWith(name + "{", StringComparison.Ordinal)))) return null;
            try
            {
                double value = evaluator.EvaluateExternal(query, seconds, function, seconds, TimeSpan.FromSeconds(1));
                return double.IsFinite(value) ? value : null;
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException)
            { return null; }
        }

        double? reported = _capacity is null ? null : Value(_capacity);
        int? capacity = reported is >= 0 and <= int.MaxValue && reported == Math.Truncate(reported.Value)
            ? (int)reported.Value : null;
        bool valid = true, pressure = capacity == 0;
        for (int i = 0; i < _queries.Length; i++)
        {
            var rule = _shared.Rules[i];
            if (Value(_queries[i]) is not { } value) { valid = false; continue; }
            if (value >= rule.StopAt) _blocked[i] = true;
            else if (value <= rule.ResumeAt) _blocked[i] = false;
            pressure |= _blocked[i] || value >= rule.StopAt - (rule.StopAt - rule.ResumeAt) * 0.2;
        }
        return new(function, uid, term, sequence, timestampMs, intervalMs, capacity,
            valid ? !_blocked.Contains(true) : null, pressure);
    }
}
