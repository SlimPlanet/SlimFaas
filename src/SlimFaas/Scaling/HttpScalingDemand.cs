using SlimFaas.Kubernetes;

namespace SlimFaas.Scaling;

// Capture once, then project the same observation for the live and simulated replica counts.
internal sealed record HttpScalingDemand(HttpDemand Demand)
{
    private HttpPressure? Prior { get; init; }
    private Observation? Observed { get; init; }
    private bool UseCapacity { get; init; }

    internal static HttpScalingDemand Capture(DeploymentInformation function, AdmissionState state,
        AdmissionState.PeerView peers, HttpPressure? previous)
    {
        var demand = state.Demand(function.Deployment, peers, out int queued, out var local);
        if (function.Scale?.HttpDemand is HttpDemandMode.Static or HttpDemandMode.Disabled ||
            function.Admission is not { Collect: true } policy)
            return new(demand);

        if (previous?.Term != peers.Term || previous.Policy != policy.Shared.Version ||
            previous.Mode != policy.Sync.Mode || previous.AsyncMetrics != policy.Async.UseMetrics) previous = null;
        int sync = policy.Sync.Mode == AdmissionMode.Default ? 0 : demand.Waiting - queued;
        bool active = sync > 0 || queued > 0 && (policy.UsesCapacity(true) || policy.UsesRules(true));
        if (!active && previous?.Sync.Baseline is null && previous?.Queue.Baseline is null) return new(demand);
        if (!active) queued = 0;

        // Identical strict admission paths share one budget, confirmation and probe.
        if (policy.Strict && policy.UsesRules(false) == policy.UsesRules(true))
        {
            sync += queued;
            queued = 0;
        }
        var prior = previous ?? new(peers.Term, policy.Shared.Version, policy.Sync.Mode, policy.Async.UseMetrics);
        return new(demand)
        {
            UseCapacity = active,
            Prior = prior,
            Observed = peers.Incomplete ? null : Measure(function, state, peers, demand, local, sync, queued, prior)
        };
    }

    internal (int? Target, string? Detail) Recommend(int replicas, out HttpPressure? pressure)
    {
        pressure = null;
        if (replicas == 0 || Prior is null) return default;
        if (Observed is not { } observation || observation.Ready != replicas)
        {
            pressure = Prior with { Sync = Prior.Sync.Pause(), Queue = Prior.Queue.Pause() };
            return UseCapacity ? (replicas, "Waiting for a complete set of fresh pod limits and gateway reports.") : default;
        }

        // A queue that can still dispatch says nothing about a closed synchronous rule.
        var direct = observation.Sync.Project(replicas, Prior.Sync, out var sync);
        var durable = observation.Queue.Project(replicas, Prior.Queue, out var queue);
        if (sync != default || queue != default) pressure = Prior with { Sync = sync, Queue = queue };
        if (!UseCapacity) return default;
        if (direct.Target != durable.Target) return direct.Target > durable.Target ? direct : durable;
        return observation.Sync.Waiting == 0 || observation.Queue.Extra > observation.Sync.Extra ? durable : direct;
    }

    private static Observation? Measure(DeploymentInformation function, AdmissionState state,
        AdmissionState.PeerView peers, HttpDemand demand, HttpDemand local, int sync, int queued, HttpPressure prior)
    {
        var policy = function.Admission!;
        var load = state.Load(function.Deployment);
        bool countReservations = policy.Strict && sync > 0 || queued > 0;
        var data = countReservations ? peers.Queues.GetValueOrDefault() : default;
        var budget = data.KeyValues is not null && (policy.Strict || policy.Async.UseMetrics)
            ? load.ReadBudget(data, function.Deployment)?.Budget : null;
        if (policy.Strict && budget is not null && budget.Term != peers.Term) return null;
        var occupancy = HttpOccupancy.Capture(data, function.Deployment, budget, peers.NowTicks);
        var durable = new Capacity();
        var synchronous = new Capacity();
        int ready = 0;
        foreach (var pod in function.Pods)
        {
            if (!AdmissionState.Ready(pod)) continue;
            string uid = AdmissionState.Identity(pod);
            int running = countReservations ? occupancy.OnPod(uid, Proxy.RoutingTarget(pod)) : 0;
            if (policy.Strict && countReservations && budget is null) running += load.RunningOn(uid);
            if (sync > 0 || prior.Sync.Baseline is not null)
            {
                int? limit = Limit(function, state, peers, pod, false);
                if (limit is null && sync > 0) return null;
                synchronous = synchronous.Add(uid, limit ?? 0, policy.Strict ? running : load.RunningOn(uid), prior.Sync);
            }
            if (queued > 0 || prior.Queue.Baseline is not null)
            {
                int? limit = Limit(function, state, peers, pod, true);
                if (limit is null && queued > 0) return null;
                durable = durable.Add(uid, limit ?? 0, running, prior.Queue);
            }
            ready++;
        }

        Measurement MeasurePath(Capacity capacity, int waiting, int occupied) =>
            new(capacity, capacity.Shortage(waiting, occupied, function.NumberParallelRequest), occupied, waiting);

        if (policy.Strict)
        {
            // Committed grants already include calls reported by gateways. When the
            // ledger is absent only the gateway counts and queue reflect those calls.
            int occupied = budget is null ? demand.Executing + occupancy.Reserved : occupancy.Total();
            // Count contention for shared slots only when synchronous calls can use them.
            // Otherwise a single runnable queue item would bypass the one-probe limit.
            int sharedWaiting = queued > 0 && synchronous.Usable > 0 ? demand.Waiting : queued;
            return new(ready, MeasurePath(synchronous, sync, occupied),
                MeasurePath(durable, sharedWaiting, occupied));
        }

        // Local sync admission and durable delivery have independent budgets.
        // Each added pod contributes its slots to every gateway independently.
        var result = MeasurePath(synchronous, local.Waiting, local.Executing);
        if (policy.Sync.Mode == AdmissionMode.Local && sync > 0)
        {
            // Peer reports contain gateway totals. Only local counters can attribute
            // an excess to a specific pod that closed after dispatch.
            var peerCapacity = synchronous with { Excess = 0 };
            foreach (var values in peers.Values)
            {
                if (!values.TryGetValue(function.Deployment, out var remote) || remote.Waiting == 0) continue;
                var peer = MeasurePath(peerCapacity, remote.Waiting, remote.Executing);
                if (result.Waiting == 0 || peer.Extra > result.Extra) result = peer;
            }
        }
        return new(ready, result, MeasurePath(durable, queued, occupancy.Total()));
    }

    private static int? Limit(DeploymentInformation function, AdmissionState state, AdmissionState.PeerView peers,
        PodInformation pod, bool asyncPath)
    {
        int? limit = state.ObservedLimit(function, pod, asyncPath, out var sample);
        return sample is not null && sample.Term != peers.Term ? null : limit;
    }

    private sealed record Observation(int Ready, Measurement Sync, Measurement Queue);

    private readonly record struct Measurement(Capacity Capacity, long Shortage, int Occupied, int Waiting)
    {
        internal long Extra => Shortage == 0 ? 0 : Capacity.Usable == 0 ? 1 :
            (long)Math.Ceiling((double)Shortage * Capacity.Usable / Capacity.Slots);

        internal (int Target, string? Detail) Project(int replicas, HttpPathPressure prior, out HttpPathPressure next)
        {
            // Replacing an original pod must not shrink the starting replica count.
            IReadOnlySet<string>? members = Capacity.Members;
            if (prior.Baseline?.Count > members?.Count) members = prior.Baseline;
            int baseline = Math.Min(replicas, members?.Count ?? replicas);
            bool saturated = Shortage > 0;
            bool confirmed = saturated && prior.Saturated;
            next = new(saturated, baseline < replicas || confirmed ? members : null);
            if (Waiting == 0) return (replicas, null);
            string detail = $"{Capacity.Slots} eligible slots, {Occupied} occupied, {Waiting} waiting.";
            if (!saturated) return (replicas, detail);
            if (!confirmed)
                return (replicas, detail + " Confirming the shortage on the next scaling pass.");

            int target = (int)Math.Clamp(baseline + Extra, replicas, int.MaxValue);
            return (target, detail + $" Unmet demand = {Shortage}. Capacity baseline = {baseline}. Capacity target = {target}.");
        }
    }

    private readonly record struct Capacity(long Slots, int Usable, long Excess, HashSet<string>? Members)
    {
        internal Capacity Add(string uid, int limit, int running, HttpPathPressure prior)
        {
            // Count the original fleet once. An added pod earns a place in the next
            // baseline only by offering slots on this path, even if they are already busy.
            var members = Members;
            if (prior.Saturated || prior.Baseline is not null)
            {
                members ??= new(StringComparer.Ordinal);
                if (prior.Baseline is null || prior.Baseline.Contains(uid) || limit > 0) members.Add(uid);
            }
            // Work already running on a now-blocked worker does not consume another worker's slots.
            return new(Slots + limit, Usable + (limit > 0 ? 1 : 0), Excess + Math.Max(0, running - limit), members);
        }

        internal long Shortage(int waiting, int occupied, int maximum)
        {
            long eligible = Math.Min(waiting, Math.Max(0, maximum - occupied));
            return Math.Max(0, eligible - Math.Max(0, Slots - Math.Max(0, occupied - Excess)));
        }
    }
}

internal readonly record struct HttpPathPressure(bool Saturated, IReadOnlySet<string>? Baseline)
{
    internal HttpPathPressure Pause() => this with { Saturated = false };
}

internal sealed record HttpPressure(long Term, string Policy, AdmissionMode Mode, bool AsyncMetrics,
    HttpPathPressure Sync = default, HttpPathPressure Queue = default);
