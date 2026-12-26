using SlimFaas.Kubernetes;

namespace SlimFaas.Scaling;

// This projection crosses the live-stream boundary. Never relay free-form diagnostic text,
// trigger names, queries or source configuration to the main dashboard.
public sealed record ScalingSummary(string Action, int Current, int Target, string Reason,
    int? HttpDemand = null, int? PerPod = null, int? WindowSeconds = null, int? Minimum = null)
{
    private static readonly ScaleBehavior Defaults = new();

    internal static ScalingSummary From(ScalingDecision decision, ScaleConfig? configuration)
    {
        int current = decision.CurrentReplicas;
        int target = decision.Application == "Accepted" && decision.AcceptedReplicas is { } accepted
            ? accepted : decision.Target;
        string action = decision.Application switch
        {
            "Accepted" when decision.AcceptedReplicas is not null =>
                target > current ? "ScaleUp" : target < current ? "ScaleDown" : "Stable",
            "NotRequired" when target == current => "Stable",
            "Failed" or "Rejected" => "Failed",
            _ => "Pending"
        };

        // The native HTTP trigger is appended after configured and stream triggers.
        var http = decision.Triggers.LastOrDefault(t => t is
        {
            Metric: "http_demand", Query: "", Source: null, State: "Valid", Simulated: false,
            MetricType: "AverageValue", Value: >= 0 and <= int.MaxValue, Threshold: >= 1 and <= int.MaxValue
        });
        int? demand = (int?)http?.Value;
        int? perPod = (int?)http?.Threshold;
        bool Has(string code)
        {
            for (int i = 0; i < decision.Reasons.Count; i++)
                if (decision.Reasons[i].Code == code) return true;
            return false;
        }

        bool steady = action == "Stable";
        bool stabilized = Has("Stabilization");
        string reason;
        int? window = null;
        if (steady && Has("MissingGateway")) reason = "MissingGateway";
        else if (steady && Has("InfrastructureBlocked")) reason = "InfrastructureBlocked";
        else if (steady && Has("DependenciesNotReady")) reason = "DependenciesNotReady";
        else if (steady && Has("InvalidSignal")) reason = "InvalidSignal";
        else if (steady && decision.ActiveHttpGuard) reason = "ActiveHttp";
        else if (stabilized || Has("PolicyLimited"))
        {
            reason = stabilized ? "Stabilization" : "PolicyLimited";
            bool up = stabilized ? decision.PolicyTarget > decision.StabilizedTarget : decision.RawTarget > current;
            var behavior = configuration?.Behavior ?? Defaults;
            var direction = up ? behavior.ScaleUp : behavior.ScaleDown;
            if (stabilized) window = direction?.StabilizationWindowSeconds;
            // Do not guess which policy constrained the target when periods differ.
            else if (direction?.Policies is { Count: > 0 } policies &&
                policies.All(p => p?.PeriodSeconds == policies[0]?.PeriodSeconds))
                window = policies[0]?.PeriodSeconds;
        }
        else if (decision.RawTarget > target && target == configuration?.ReplicaMax) reason = "Maximum";
        else if (target == decision.Minimum && (decision.RawTarget < target ||
            steady && demand is null or 0 && decision.RawTarget is null or 0)) reason = "Minimum";
        else if (steady) reason = Has("InactivityPending") ? "InactivityPending" : "Stable";
        else if (demand > 0 && http?.RawTarget == decision.RawTarget) reason = "HttpDemand";
        else if (Has("StreamDemand")) reason = "StreamDemand";
        else if (Has("ExternalWake")) reason = "ExternalWake";
        else if (Has("ActivityWake")) reason = "ActivityWake";
        else if (demand == 0 && decision.RawTarget == 0) reason = "HttpDemand";
        else if (decision.RawTarget is null && Has("InactivityElapsed")) reason = "InactivityElapsed";
        else reason = "Metrics";

        if (steady && reason is not ("Stable" or "Minimum")) action = "Hold";
        return new(action, current, target, reason, demand, perPod, window > 0 ? window : null, decision.Minimum);
    }
}
