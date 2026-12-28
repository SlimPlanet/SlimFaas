using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.Metrics;
using System.Text.Json.Serialization;
using SlimData;
using SlimData.Commands;
using SlimFaas.Kubernetes;
using SlimFaas.Workers;

namespace SlimFaas;

internal enum ScrapeReason { Unknown, Idle, Executing, Waiting, Metrics, Busy }

internal sealed record PodSample(string Function, string Incarnation, long Term, long Sequence,
    long TimestampMs, int IntervalMs, int? Capacity, bool? Eligible, bool Pressure, string Policy = "", string? MetricsUrl = null)
{
    // Fixed-size hints travel with the existing sample. Resolve thresholds against
    // the local policy instead of copying queries or per-rule arrays to the wire.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ScrapeReason Reason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int BlockingRule { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Observed { get; init; }
    internal long ExpiresMs => TimestampMs + 2L * IntervalMs;
}

internal sealed record HttpDemand(int Waiting, int Executing, long RecentTicks = 0)
{
    internal long Total => (long)Waiting + Executing;
}

internal sealed record AdmissionReport(string Node, Dictionary<string, HttpDemand> Demand, long Term, long Cursor,
    long Incarnation, long Sequence, long ObservedMs, bool Reset, bool More = false, long? ScanStartedMs = null, string? GatewayUid = null)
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
    internal static readonly Counter<long> Reselections = Meter.CreateCounter<long>("local_reselections");
    internal static readonly Counter<long> Unexpected = Meter.CreateCounter<long>("uncertain");
}

public sealed class AdmissionState(TimeProvider? timeProvider = null)
{
    private readonly ConcurrentDictionary<string, FunctionLoad> _loads = new(StringComparer.Ordinal);
    private sealed record Peer(long Term, string? GatewayUid, long Incarnation, long Sequence, long Seen, long ScanStarted, bool Complete,
        ImmutableDictionary<string, HttpDemand> Values, ImmutableHashSet<long> Retired);

    private readonly ConcurrentDictionary<string, Peer> _peers = new(StringComparer.Ordinal);
    private string[] _expected = [];
    private bool _draining;
    private readonly HashSet<(string Name, string? Uid)> _membership = [];
    private long _term;
    internal const int LifetimeMs = 3000;
    internal bool Incomplete => CapturePeers().Incomplete;
    private readonly SortedSet<(long Sequence, PodSample? Sample)> _ordered = new(
        Comparer<(long Sequence, PodSample? Sample)>.Create(static (a, b) => a.Sequence.CompareTo(b.Sequence)));
    private Dictionary<string, string>? _policies;
    private DeploymentsInformations? _retained;
    internal IEnumerable<KeyValuePair<string, FunctionLoad>> Loads => _loads;
    private readonly ConcurrentDictionary<(string Function, string Pod), PodSample> _samples = new();
    internal Func<SlimDataPayload>? ReadQueues { get; set; }
    internal Func<long>? ReadTerm { get; set; }
    internal Func<bool>? HasConsensus { get; set; }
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

    internal sealed record PeerView(bool Incomplete, ImmutableDictionary<string, HttpDemand>[] Values,
        SlimDataPayload? Queues, long NowTicks, long Term);
    internal PeerView CapturePeers(DeploymentsInformations? inventory = null)
    {
        lock (_publication)
        {
            long now = Now;
            long term = ReadTerm?.Invoke() ?? _term;
            bool changed = inventory is not null && !ReferenceEquals(inventory, _retained) &&
                (inventory.SlimFaas.Pods.Any(p => p.IsTerminating) ||
                 !_membership.SetEquals(inventory.SlimFaas.Pods.Select(p => (p.Name, p.Uid))));
            bool incomplete = changed || _draining || _expected.Any(node => !_peers.TryGetValue(node, out var peer) ||
                peer.Term != term || !peer.Complete || now - peer.ScanStarted >= LifetimeMs);
            return new(incomplete, _peers.Values.Where(p => p.Term == term && now - p.Seen < LifetimeMs)
                .Select(p => p.Values).ToArray(), ReadQueues?.Invoke(), Clock.GetUtcNow().Ticks, term);
        }
    }

    internal HttpDemand Demand(string name, PeerView? view = null) => Demand(name, view ?? CapturePeers(), out _, out _);

    internal HttpDemand Demand(string name, PeerView view, out int queuedWaiting, out HttpDemand local)
    {
        queuedWaiting = 0;
        local = Load(name).Snapshot();
        int waiting = local.Waiting, running = local.Executing;
        // The committed queue survives elections and is counted once per view.
        if (view.Queues is { } data && data.Queue("Queue:" + name) is { Count: > 0 } queue)
        {
            queuedWaiting = queue.Counts(view.NowTicks, includeProtected: false).Available;
            waiting += queuedWaiting;
            running += queue.Running(view.NowTicks);
        }
        long recent = 0;
        foreach (var values in view.Values)
            if (values.TryGetValue(name, out var remote))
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
            if (_retained is not null && !_membership.Contains((report.Node, report.GatewayUid))) return Reset();
            if (report.Term != term || report.Sequence < 1 || report.Incarnation <= 0 ||
                report.ScanStartedMs > report.ObservedMs || report.ObservedMs > now + 1000 || report.ObservedMs <= now - LifetimeMs ||
                report.Demand.Count > AdmissionReport.Limit || term < _term)
                return Reset();

            if (term != _term) _retained = null;
            _term = term;
            _peers.TryGetValue(report.Node, out var previous);
            var retired = ImmutableHashSet<long>.Empty;
            if (previous is not null && previous.Term == term)
            {
                retired = previous.Retired;
                if (previous.Incarnation == report.Incarnation)
                {
                    if (previous.Sequence >= report.Sequence) return Reset();
                }
                else
                {
                    // Startup ticks can move backwards. A fresh reset can take over
                    // an expired peer, but no frame can revive a displaced session.
                    if (!report.Reset || retired.Contains(report.Incarnation) ||
                        previous.Incarnation > report.Incarnation && now - previous.Seen < LifetimeMs)
                        return Reset();
                    retired = retired.Add(previous.Incarnation);
                }
            }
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
            _peers[report.Node] = new(term, report.GatewayUid, report.Incarnation, report.Sequence,
                Math.Min(now, report.ObservedMs), Math.Min(now, report.ScanStartedMs ?? report.ObservedMs),
                !report.More, values, retired);

            long cursor = report.Cursor;
            if (_ordered.Count == 0 || cursor >= _sequence) return new(term, cursor, [], report.Sequence);
            // Superseded sequence numbers are absent. Seek directly to the first unsent change.
            List<PodSample> page = new(AdmissionReport.Limit);
            bool more = false;
            foreach (var entry in _ordered.GetViewBetween((cursor + 1, null), (long.MaxValue, null)))
            {
                var sample = entry.Sample!;
                if (sample.Term != term || sample.ExpiresMs <= now) continue;
                if (page.Count == AdmissionReport.Limit) { more = true; break; }
                page.Add(sample);
                cursor = sample.Sequence;
            }
            return new(term, more ? cursor : _sequence, page.ToArray(), report.Sequence, more);
        }
    }

    internal void UpdatePolicies(DeploymentsInformations snapshot)
    {
        var policies = snapshot.Functions.Where(f => f.Admission?.Collect == true)
            .ToDictionary(f => f.Deployment, f => f.Admission!.Shared.Version, StringComparer.Ordinal);
        lock (_publication)
        {
            if (_policies?.Count == policies.Count &&
                policies.All(pair => _policies.GetValueOrDefault(pair.Key) == pair.Value)) return;
            _policies = policies;
            foreach (var entry in _samples)
                if (policies.GetValueOrDefault(entry.Key.Function) != entry.Value.Policy)
                    RemoveSample(entry.Key, entry.Value);
        }
    }

    private void RemoveSample((string Function, string Pod) key, PodSample sample)
    {
        _samples.TryRemove(key, out _);
        RemovePublished(sample);
    }

    private void RemovePublished(PodSample sample)
    {
        // A sample received as a follower may have the same sequence as a local publication.
        if (_ordered.TryGetValue((sample.Sequence, sample), out var entry) && ReferenceEquals(entry.Sample, sample))
            _ordered.Remove(entry);
    }

    internal void Retain(DeploymentsInformations snapshot, long term, string self)
    {
        lock (_publication)
        {
            if (term < _term || (term == _term && ReferenceEquals(snapshot, _retained))) return;
            _retained = snapshot;
            _term = term;
            // A terminating gateway can keep streaming after traffic stops.
            // No amount of silence proves that the last stream has ended.
            _draining = snapshot.SlimFaas.Pods.Any(p => p.IsTerminating);
            _membership.Clear();
            foreach (var pod in snapshot.SlimFaas.Pods)
                _membership.Add((pod.Name, pod.Uid));
            _expected = _membership.Where(p => p.Name != self).Select(p => p.Name).ToArray();
            if (!_samples.IsEmpty)
            {
                var ready = snapshot.Functions.Where(f => f.Admission?.Collect == true)
                    .SelectMany(f => f.Pods.Where(Ready).Select(p => (f.Deployment, Identity(p), p.MetricsTarget()))).ToHashSet();
                foreach (var (key, sample) in _samples)
                    if (sample.Term != term || !ready.Contains((key.Function, key.Pod, sample.MetricsUrl)))
                        RemoveSample(key, sample);
            }
            foreach (var (node, peer) in _peers)
                if (peer.Term != term || !_expected.Contains(node) || !_membership.Contains((node, peer.GatewayUid)))
                    _peers.TryRemove(new(node, peer));
        }
        var functions = snapshot.Functions.Select(f => f.Deployment).ToHashSet(StringComparer.Ordinal);
        foreach (var function in snapshot.Functions)
            if (_loads.TryGetValue(function.Deployment, out var current)) current.RetainDispatches(function.Pods);
        foreach (var pair in _loads)
            if (!functions.Contains(pair.Key) && pair.Value.Snapshot().Total == 0) _loads.TryRemove(pair);
    }

    internal bool PublishLocal(PodSample sample)
    {
        lock (_publication) return PublishCore(sample with { Sequence = ++_sequence }, true);
    }

    internal bool Publish(PodSample sample)
    {
        lock (_publication) return PublishCore(sample, false);
    }

    private bool PublishCore(PodSample sample, bool local)
    {
        if (sample.Term < _term || _policies is not null &&
            _policies.GetValueOrDefault(sample.Function) != sample.Policy) return false;
        var key = (sample.Function, sample.Incarnation);
        if (_samples.TryGetValue(key, out var old))
        {
            if (old.Term > sample.Term || old.Term == sample.Term && old.Sequence >= sample.Sequence) return false;
            RemovePublished(old);
        }
        _samples[key] = sample;
        if (local) _ordered.Add((sample.Sequence, sample));
        if (_loads.TryGetValue(sample.Function, out var load)) load.WakeLocalWaiters();
        Changed.Pulse();
        return true;
    }

    internal PodSample? LastSample(string name, string uid) => _samples.GetValueOrDefault((name, uid));

    internal PodSample? Sample(string name, string uid) =>
        _samples.TryGetValue((name, uid), out var sample) && Now >= sample.TimestampMs && Now < sample.ExpiresMs
            ? sample : null;

    internal int Limit(DeploymentInformation f, PodInformation pod, bool asyncPath, out PodSample? sample)
        => ObservedLimit(f, pod, asyncPath, out sample) ?? 0;

    // Unknown telemetry closes admission, but is not evidence that a worker is saturated.
    internal int? ObservedLimit(DeploymentInformation f, PodInformation pod, bool asyncPath, out PodSample? sample)
    {
        sample = null;
        int limit = f.NumberParallelRequestPerPod;
        if (f.Admission is not { } config || !config.UsesRules(asyncPath) && !config.UsesCapacity(asyncPath))
            return limit;
        sample = Sample(f.Deployment, Identity(pod));
        if (sample is null || sample.Policy != config.Shared.Version || sample.MetricsUrl != pod.MetricsTarget() ||
            config.UsesRules(asyncPath) && sample.Eligible is null ||
            config.UsesCapacity(asyncPath) && sample.Capacity is null) return null;
        if (config.UsesRules(asyncPath) && sample.Eligible == false) return 0;
        return config.UsesCapacity(asyncPath) ? Math.Min(sample.Capacity ?? 0, limit) : limit;
    }
}

// Every committed ledger update publishes a fresh metadata value.
internal sealed record BudgetView(ReadOnlyMemory<byte> Value, HttpBudget Budget);

internal sealed class FunctionLoad
{
    private readonly Lock _budgetGate = new();
    private BudgetView? _view;
    private (long At, long Ordinal)? _expiryCursor;

    internal BudgetView? ReadBudget(SlimDataPayload payload, string function)
    {
        if (!payload.KeyValues.TryGetValue(HttpAdmissionStore.Prefix + function, out var value))
        {
            lock (_budgetGate) Volatile.Write(ref _view, null);
            return null;
        }
        // ReadOnlyMemory equality includes backing storage, offset and length.
        // Slot changes do not necessarily change the configuration revision.
        var view = Volatile.Read(ref _view);
        if (view is not null && view.Value.Equals(value)) return view;
        lock (_budgetGate)
        {
            if (_view is null || !_view.Value.Equals(value)) Volatile.Write(ref _view, new(value, HttpAdmissionStore.Read(payload, function)!));
            return _view;
        }
    }

    internal List<QueueElement> ExpiredPage(IndexedQueue queue, long now)
    {
        lock (_budgetGate) return queue.ExpiredPage(now, ref _expiryCursor, 32);
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _active = new(StringComparer.Ordinal);
    internal sealed class Waiter(long ordinal)
    {
        internal long Ordinal { get; } = ordinal;
        internal TaskCompletionSource? Available { get; set; }
    }

    private LinkedList<Waiter>? _waiting;
    private int _executing;
    private int _cursor;
    private int _claiming;

    internal HttpDemand Snapshot() { lock (_gate) return new(_waiting?.Count ?? 0, _executing - _claiming); }

    internal LinkedListNode<Waiter>? TryWait(int maximum)
    {
        lock (_gate)
        {
            if ((_waiting?.Count ?? 0) >= maximum) return null;
            _waiting ??= new();
            return _waiting.AddLast(new Waiter((_waiting.Last?.Value.Ordinal ?? 0) + 1));
        }
    }

    // Only the oldest window competes for strict claims. Later arrivals cannot
    // repeatedly overtake blocked requests on every capacity notification.
    internal bool CanAttempt(LinkedListNode<Waiter>? waiter, int parallelism)
    {
        lock (_gate)
        {
            if (_waiting?.First is not { } first || _waiting.Count < parallelism) return true;
            return waiter is not null && waiter.Value.Ordinal - first.Value.Ordinal < parallelism;
        }
    }

    // Arm before checking capacity so a release between selection and suspension is visible.
    internal Task ObserveLocalSlot(Waiter waiter)
    {
        lock (_gate)
        {
            if (waiter.Available is null || waiter.Available.Task.IsCompleted)
                waiter.Available = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return waiter.Available.Task;
        }
    }

    // A new sample can reopen several slots at once. A single completion frees only one.
    internal void WakeLocalWaiters()
    {
        lock (_gate)
        {
            if (_waiting is null) return;
            foreach (var waiter in _waiting) waiter.Available?.TrySetResult();
        }
    }

    private void WakeNextLocalWaiter()
    {
        if (_waiting is null) return;
        foreach (var waiter in _waiting)
            if (waiter.Available?.TrySetResult() == true) return;
    }

    internal void StopWaiting(LinkedListNode<Waiter> waiter, bool confirmed = false)
    {
        lock (_gate)
        {
            if (confirmed) _claiming--;
            _waiting!.Remove(waiter);
            if (!confirmed && waiter.Value.Available?.Task.IsCompleted == true) WakeNextLocalWaiter();
        }
    }

    internal PodInformation? TryStart(DeploymentInformation f, AdmissionState state,
        Func<PodInformation, bool>? eligible = null, bool waiting = false, int available = int.MaxValue)
        => TryStart(f, state, out _, eligible, waiting, available);

    internal PodInformation? TryStart(DeploymentInformation f, AdmissionState state, out DispatchWindow? dispatches,
        Func<PodInformation, bool>? eligible, bool waiting, int available)
    {
        dispatches = null;
        lock (_gate)
        {
            // A wake-up can expose just one free slot to the entire local wait queue.
            if (waiting && _claiming >= available) return null;
            if (!f.EndpointReady || f.Pods.Count == 0 || _executing >= f.NumberParallelRequest) return null;
            int offset = -1, selectedCount = int.MaxValue, selectedLimit = 0, earlierLimit = 0;
            for (int i = 0; i < f.Pods.Count; i++)
            {
                var pod = f.Pods[(_cursor + i) % f.Pods.Count];
                if (!AdmissionState.Ready(pod)) continue;
                int count = _active.GetValueOrDefault(AdmissionState.Identity(pod));
                if (count >= selectedCount)
                {
                    // This pod's capacity was not read. Keep the tie check conservative.
                    earlierLimit = f.NumberParallelRequestPerPod;
                    continue;
                }
                int limit = state.Limit(f, pod, false, out _);
                if (count >= limit || eligible is not null && !eligible(pod)) continue;
                earlierLimit = Math.Max(earlierLimit, selectedLimit);
                offset = i;
                selectedCount = count;
                selectedLimit = limit;
                if (selectedCount == 0) break;
            }
            if (offset < 0) return null;

            // Keep least-connections ordering for unequal loads. An earlier pod
            // with more calls can tie the winner only at exactly the same utilization.
            if (offset > 0 && selectedCount > 0 && selectedLimit < earlierLimit)
            {
                for (int i = 0; i < offset; i++)
                {
                    var pod = f.Pods[(_cursor + i) % f.Pods.Count];
                    if (!AdmissionState.Ready(pod)) continue;
                    int count = _active.GetValueOrDefault(AdmissionState.Identity(pod));
                    if (count <= selectedCount) continue;
                    int limit = state.Limit(f, pod, false, out _);
                    if (count >= limit || (long)count * selectedLimit != (long)selectedCount * limit ||
                        eligible is not null && !eligible(pod)) continue;
                    offset = i;
                    selectedCount = count;
                    break;
                }
            }
            int index = (_cursor + offset) % f.Pods.Count;
            var selected = f.Pods[index];
            _cursor = (index + 1) % f.Pods.Count;
            var uid = AdmissionState.Identity(selected);
            _active[uid] = selectedCount + 1;
            dispatches = GetDispatchWindow(uid, state.Clock);
            _executing++;
            if (waiting) _claiming++;
            return selected;
        }
    }

    private Dictionary<string, DispatchWindow>? _dispatches;

    internal DispatchWindow DispatchesFor(string uid, TimeProvider clock)
    {
        lock (_gate) return GetDispatchWindow(uid, clock);
    }

    private DispatchWindow GetDispatchWindow(string uid, TimeProvider clock)
    {
        _dispatches ??= new(StringComparer.Ordinal);
        if (!_dispatches.TryGetValue(uid, out var window)) _dispatches.Add(uid, window = new(clock));
        return window;
    }

    internal long RecentDispatches(string uid, long nowMs)
    {
        DispatchWindow? window;
        lock (_gate) window = _dispatches?.GetValueOrDefault(uid);
        return window?.Count(nowMs) ?? 0;
    }

    internal void RetainDispatches(IList<PodInformation> pods)
    {
        lock (_gate)
        {
            if (_dispatches is not { Count: > 0 }) return;
            var live = pods.Select(AdmissionState.Identity).ToHashSet(StringComparer.Ordinal);
            foreach (var uid in _dispatches.Keys)
                if (!live.Contains(uid)) _dispatches.Remove(uid);
        }
    }

    internal int RunningOn(string uid)
    {
        lock (_gate) return _active.GetValueOrDefault(uid);
    }

    internal void StartDefault()
    {
        lock (_gate)
        {
            _active[string.Empty] = _active.GetValueOrDefault(string.Empty) + 1;
            _executing++;
        }
    }

    internal void Finish(string uid, bool waiting = false, bool notify = true)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(uid, out int count)) return;
            if (count == 1) _active.Remove(uid);
            else _active[uid] = count - 1;
            _executing--;
            if (waiting) _claiming--;
            if (notify) WakeNextLocalWaiter();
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
    internal IReadOnlyCollection<string> MetricNames { get; }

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
        MetricNames = registry.GetRequestedMetricNames();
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
        // The parser already bounded this scrape. Do not truncate a valid selection at the history default.
        var store = new InMemoryMetricsStore(_registry, maxSeries: Math.Max(1, metrics.Count), maxPointsPerSeries: 1);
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
        int? capacity = reported is >= 0 and <= int.MaxValue && double.IsInteger(reported.Value)
            ? (int)reported.Value : null;
        bool valid = true, pressure = capacity == 0;
        int blockingRule = 0;
        double? observed = null;
        for (int i = 0; i < _queries.Length; i++)
        {
            var rule = _shared.Rules[i];
            if (Value(_queries[i]) is not { } value) { valid = false; continue; }
            if (value >= rule.StopAt) _blocked[i] = true;
            else if (value <= rule.ResumeAt) _blocked[i] = false;
            if (_blocked[i] && blockingRule == 0)
            {
                blockingRule = i + 1;
                observed = value;
            }
            pressure |= _blocked[i] || value >= rule.StopAt - (rule.StopAt - rule.ResumeAt) * 0.2;
        }
        return new(function, uid, term, sequence, timestampMs, intervalMs, capacity,
            valid ? !_blocked.Contains(true) : null, pressure, _shared.Version)
        {
            BlockingRule = blockingRule, Observed = observed
        };
    }
}
