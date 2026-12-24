using SlimData;
using SlimData.Commands;
using SlimFaas.Kubernetes;

namespace SlimFaas.Endpoints;

// Project only synchronous pod admission. The default service route and asynchronous
// policy do not describe the eligibility of a direct synchronous target.
internal static class AdmissionDashboard
{
    internal static FunctionStatusDetailed[] ForBrowser(IReadOnlyList<FunctionStatusDetailed> functions,
        DeploymentsInformations inventory, AdmissionState? state)
    {
        var result = functions.Select(StatusStreamPrivacy.ForBrowser).ToArray();
        if (state is null) return result;
        var routed = inventory.Functions.Where(f => f.Admission is { Sync.Mode: not AdmissionMode.Default })
            .ToDictionary(f => f.Deployment, StringComparer.Ordinal);
        if (routed.Count == 0) return result;
        var now = state.Clock.GetUtcNow();
        long? term = state.ReadTerm?.Invoke();
        var payload = routed.Values.Any(f => f.Admission!.Strict) && state.HasConsensus?.Invoke() != false
            ? state.ReadQueues?.Invoke() : null;
        for (int i = 0; i < result.Length; i++)
        {
            if (!routed.TryGetValue(result[i].Name, out var function)) continue;
            // The status cache and live inventory can straddle a rolling deployment.
            // Never project an old replica's counters onto its replacement.
            var pods = functions[i].Pods;
            if (pods.Count != function.Pods.Count || !pods.Zip(function.Pods).All(pair =>
                pair.First.Uid == pair.Second.Uid && pair.First.Name == pair.Second.Name &&
                pair.First.Identity == pair.Second.Ip && pair.First.Ready == (pair.Second.Ready == true) &&
                pair.First.Lifecycle == pair.Second.ObservedLifecycle)) continue;
            result[i] = Project(result[i], function, state, now, term, payload);
        }
        return result;
    }

    private static FunctionStatusDetailed Project(FunctionStatusDetailed status, DeploymentInformation function,
        AdmissionState state, DateTimeOffset now, long? term, SlimDataPayload? payload)
    {
        var policy = function.Admission!;
        var load = state.Load(function.Deployment);
        var demand = load.Snapshot();
        int remaining = Math.Max(0, function.NumberParallelRequest - demand.Executing);
        HttpOccupancy? occupancy = null;
        Dictionary<string, PodBudget>? targets = null;
        if (policy.Strict && payload is { KeyValues: not null } data &&
            load.ReadBudget(data, function.Deployment)?.Budget is { Maximum: > 0 } budget &&
            (term is null || budget.Term == term))
        {
            occupancy = HttpOccupancy.Capture(data, function.Deployment, budget, now.Ticks);
            targets = budget.Pods.ToDictionary(p => p.Incarnation, StringComparer.Ordinal);
            remaining = Math.Clamp(budget.Maximum - occupancy.Value.Total(), 0, remaining);
        }
        long dispatches = 0;
        int available = 0;
        for (int i = 0; i < function.Pods.Count; i++)
        {
            var pod = function.Pods[i];
            string uid = AdmissionState.Identity(pod);
            string target = Proxy.RoutingTarget(pod);
            int local = load.RunningOn(uid);
            int? used = policy.Strict ? occupancy?.OnPod(uid, target) : local;
            var reservation = targets?.GetValueOrDefault(uid);
            var admission = Observe(function, pod, state, now.ToUnixTimeMilliseconds(), term,
                used, local, remaining, reservation?.Target == target ? reservation : null,
                load.RecentDispatches(uid, now.ToUnixTimeMilliseconds()));
            dispatches += admission.Dispatches;
            available += Math.Min(remaining - available, admission.Usable);
            status.Pods[i] = status.Pods[i] with { Admission = admission };
        }
        return status with
        {
            Admission = new(policy.Sync.Mode.ToString(), demand.Waiting,
                policy.Strict && occupancy is null ? null : available, dispatches, DispatchWindow.Seconds)
        };
    }

    private static PodAdmissionStatus Observe(DeploymentInformation function, PodInformation pod, AdmissionState state,
        long now, long? term, int? used, int local, int remaining, PodBudget? reservation, long dispatches)
    {
        var policy = function.Admission!;
        int configured = function.NumberParallelRequestPerPod;
        int? admitted = state.ObservedLimit(function, pod, false, out var sample);
        sample ??= policy.Collect ? state.LastSample(function.Deployment, AdmissionState.Identity(pod)) : null;
        if (sample is not null && (sample.Policy != policy.Shared.Version || sample.MetricsUrl != pod.MetricsTarget()))
            sample = null;
        bool stale = sample is not null && (now >= sample.ExpiresMs || now < sample.TimestampMs ||
            term is not null && sample.Term != term);
        var scrape = sample is null ? null : Scrape(sample, now);
        int? reported = stale ? null : sample?.Capacity;
        int? limit = reported is { } capacity && policy.UsesCapacity(false) ? Math.Min(configured, capacity) : configured;
        if (stale || admitted is null) limit = null;
        BlockingRuleStatus? rule = null;
        int usable = 0;
        string reason;
        if (pod.IsTerminating) reason = "Draining";
        else if (!function.EndpointReady || !AdmissionState.Ready(pod)) reason = "NotReady";
        else if (stale) reason = "Stale";
        else if (limit is null) reason = "Missing";
        else if (policy.UsesRules(false) && sample?.Eligible == false)
        {
            reason = "Paused";
            if (sample.BlockingRule > 0 && sample.BlockingRule <= policy.Shared.Rules.Length &&
                sample.Observed is { } value && double.IsFinite(value))
            {
                var thresholds = policy.Shared.Rules[sample.BlockingRule - 1];
                rule = new(sample.BlockingRule, value, thresholds.StopAt, thresholds.ResumeAt);
            }
        }
        else if (limit == 0) reason = "Full";
        else if (policy.Strict && reservation is not { Sync: true }) reason = "WaitingForBudget";
        else
        {
            if (reservation is not null) limit = Math.Min(limit.Value, reservation.Capacity);
            int occupied = Math.Max(used ?? 0, local);
            usable = Math.Clamp(limit.Value - occupied, 0, remaining);
            reason = occupied >= limit ? "Full" : remaining == 0 ? "FunctionFull" :
                5L * occupied >= 4L * limit ? "NearCapacity" : "Available";
        }
        return new(reason, used, reported, configured, limit, usable, dispatches, scrape, rule);
    }

    private static ScrapeStatus Scrape(PodSample sample, long now)
    {
        string? mode = sample.Reason switch
        {
            ScrapeReason.Idle => "Idle",
            ScrapeReason.Executing => "Active",
            ScrapeReason.Waiting or ScrapeReason.Metrics or ScrapeReason.Busy => "Pressure",
            _ => null
        };
        return new(mode, mode is null ? null : sample.Reason.ToString(), sample.IntervalMs, Math.Max(0, now - sample.TimestampMs));
    }
}
