using SlimFaas.Kubernetes;

namespace SlimFaas.Scaling;

// Only a real scaling pass advances the confirmation of a shortage. The simulator and
// reduction rechecks read the last observation without changing the next decision.
internal sealed record HttpScalingDemand(HttpDemand Demand, int? Target = null, string? Detail = null,
    HttpPressure? Pressure = null)
{
    internal static HttpScalingDemand Capture(DeploymentInformation function, AdmissionState state,
        AdmissionState.PeerView peers, HttpScalingDemand? previous)
    {
        var demand = state.Demand(function.Deployment, peers, out int queued);
        var mode = function.Scale?.HttpDemand ?? HttpDemandMode.Auto;
        int replicas = function.Replicas;
        if (mode != HttpDemandMode.Auto || function.Admission is not { Collect: true } policy ||
            demand.Waiting == 0 || replicas == 0)
            return new(demand);

        var prior = previous?.Pressure;
        if (prior?.Term != peers.Term || prior.Policy != policy.Shared.Version) prior = null;
        var pending = new HttpPressure(peers.Term, policy.Shared.Version, prior?.Baseline ?? replicas,
            prior?.Slots ?? 0, false);
        int sync = demand.Waiting - queued;
        if (sync == 0 && !policy.UsesCapacity(true) && !policy.UsesRules(true))
            return new(demand, Pressure: pending);
        if (peers.Incomplete || Measure(function, state, peers, sync, queued) is not { } limits)
            return new(demand, replicas, "Waiting for a complete set of fresh pod limits and gateway reports.", pending);

        var (shared, synchronous) = limits;
        long waiting = Math.Min(demand.Waiting, Math.Max(0, function.NumberParallelRequest - demand.Executing));
        long shortage = shared.Shortage(waiting, demand.Executing);
        var capacity = shared;
        if (sync > 0 && queued > 0)
        {
            long syncShortage = synchronous.Shortage(Math.Min(sync, waiting), demand.Executing);
            if (syncShortage > shortage)
            {
                capacity = synchronous;
                shortage = syncShortage;
            }
        }
        string detail = $"{capacity.Slots} eligible slots, {demand.Executing} executing, {demand.Waiting} waiting.";
        if (shortage == 0) return new(demand, replicas, detail, pending);
        // Do not repeatedly add replicas when new workers bring no usable capacity.
        int baseline = capacity.Slots > pending.Slots ? replicas : pending.Baseline;
        var pressure = pending with { Baseline = baseline, Slots = capacity.Slots, Saturated = true };
        if (prior?.Saturated != true)
            return new(demand, replicas, detail + " Confirming the shortage on the next scaling pass.", pressure);

        // Project the shortfall using the mean positive limit. With no usable pod, try one.
        long extra = capacity.Usable == 0 ? 1 : (long)Math.Ceiling((double)shortage * capacity.Usable / capacity.Slots);
        int target = (int)Math.Clamp(baseline + extra, replicas, int.MaxValue);
        return new(demand, target, detail + $" Unmet demand = {shortage}. Capacity target = {target}.", pressure);
    }

    private static (Capacity Shared, Capacity Sync)? Measure(DeploymentInformation function,
        AdmissionState state, AdmissionState.PeerView peers, int sync, int queued)
    {
        // Strict delivery can share the capacity gauge while skipping sync-only rules.
        // Count shared slots once, then check whether the stricter path is itself short.
        var shared = new Capacity();
        var synchronous = new Capacity();
        int ready = 0;
        var load = state.Load(function.Deployment);
        // Strict grants include work routed by other gateways. Count them instead of
        // adding them to the leader's own counters. The queue is already in this view.
        var budget = function.Admission?.Strict == true && peers.Queues is { KeyValues: not null } data
            ? load.ReadBudget(data, function.Deployment)?.Budget : null;
        var grants = budget?.Term == peers.Term
            ? budget.Grants.CountBy(g => g.Incarnation, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal)
            : null;
        var queue = peers.Queues?.Queue("Queue:" + function.Deployment);
        foreach (var pod in function.Pods)
        {
            if (!AdmissionState.Ready(pod)) continue;
            int? direct = sync > 0 ? Limit(pod, false) : 0;
            int? durable = queued > 0 ? Limit(pod, true) : 0;
            if (direct is null || durable is null) return null;
            string uid = AdmissionState.Identity(pod);
            int running = grants?.GetValueOrDefault(uid) ?? load.RunningOn(uid);
            if (queue is { Count: > 0 }) running += queue.Running(peers.NowTicks, Proxy.RoutingTarget(pod));
            synchronous = synchronous.Add(direct.Value, running);
            shared = shared.Add(Math.Max(direct.Value, durable.Value), running);
            ready++;
        }
        // Never extrapolate during rollout or while a requested replica is starting.
        return ready == function.Replicas ? (shared, synchronous) : null;

        int? Limit(PodInformation pod, bool asyncPath)
        {
            int? value = state.ObservedLimit(function, pod, asyncPath, out var sample);
            return sample is not null && sample.Term != peers.Term ? null : value;
        }
    }

    private readonly record struct Capacity(long Slots, int Usable, long Excess)
    {
        // Work already running on a now-blocked worker does not consume another worker's slots.
        internal Capacity Add(int limit, int running) =>
            new(Slots + limit, Usable + (limit > 0 ? 1 : 0), Excess + Math.Max(0, running - limit));

        internal long Shortage(long waiting, int executing) =>
            Math.Max(0, waiting - Math.Max(0, Slots - Math.Max(0, executing - Excess)));
    }
}

internal sealed record HttpPressure(long Term, string Policy, int Baseline, long Slots, bool Saturated);
