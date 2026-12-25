using SlimFaas.Kubernetes;
using SlimFaas.Scaling;

namespace SlimFaas.Tests.Scaling;

public sealed class ScalingSummaryTests
{
    private readonly ScalingTestFixture _fixture = new();
    private readonly ScaleConfig _config = new()
    {
        ReplicaMax = 3,
        Behavior = new()
        {
            ScaleUp = new() { StabilizationWindowSeconds = 2 },
            ScaleDown = new() { StabilizationWindowSeconds = 5 }
        }
    };

    private ScalingDecision Decide(int current, int demand, ScalingHistory? history = null)
    {
        var trigger = ReplicasService.HttpTrigger(8);
        var function = new DeploymentInformation(_fixture.Name, "default", [], new(), current,
            ReplicasMin: 1, Scale: _config with { Triggers = [trigger] });
        var now = _fixture.Time.Now.UtcDateTime;
        var context = new ScalingFunctionContext(function, now, now.Ticks, null, now.Ticks, 30, false, true,
            null, HttpDemand: demand, ActiveHttp: Math.Min(demand, current * 8));
        var evaluation = new ScalerEvaluation([new(trigger, new(ScalerState.Valid, demand, demand > 0))]);
        var metrics = ScalingDecisionCalculator.PreviewMetrics(context, evaluation, history ?? new([], []));
        return ScalingDecisionCalculator.Calculate(context, evaluation, metrics);
    }

    private ScalingSummary Record(ScalingDecision decision)
    {
        _fixture.Diagnostics.Record(decision, _config);
        return _fixture.Diagnostics.GetSummaries()[_fixture.Name];
    }

    [Fact]
    public void AcceptedChangesSurviveSteadyUpdatesButNeverMaskNewHoldsOrFailures()
    {
        var up = Decide(1, 18);
        Assert.Equal("Pending", Record(up).Action);
        Assert.Equal("Pending", Record(up with { Application = "Sent" }).Action);
        var accepted = up with { Application = "Accepted", AcceptedReplicas = 3 };
        var summary = Record(accepted);
        Assert.Equal(new("ScaleUp", 1, 3, "HttpDemand", 18, 8, Minimum: 1), summary);
        _fixture.Time.Now = _fixture.Time.Now.AddSeconds(4);
        Assert.Equal(summary, Record(Decide(3, 18) with { ReadyReplicas = 2 }));
        Assert.Equal("Stable", Record(Decide(3, 18) with { ReadyReplicas = 3 }).Action);
        Record(accepted);
        Assert.Equal(new("Hold", 3, 3, "ActiveHttp", 2, 8, Minimum: 1), Record(Decide(3, 2)));
        Record(accepted);
        Assert.Equal("Failed", Record(up with { Application = "Failed" }).Action);
        Assert.Equal(2, Record(accepted with { AcceptedReplicas = 2 }).Target);
    }

    [Fact]
    public void WindowsFollowTheConstrainedDirectionAndAcceptedReductionsExpire()
    {
        var restrained = Decide(1, 18, new([new(999, 1)], []));
        Assert.Equal(new("Hold", 1, 1, "Stabilization", 18, 8, 2, 1), Record(restrained));
        var down = Decide(3, 0, new([], [new(999, 3)]));
        Assert.Equal(new("Hold", 3, 3, "Stabilization", 0, 8, 5, 1), Record(down));
        var step = Decide(3, 0, new([], [new(999, 2)])) with { Application = "Accepted", AcceptedReplicas = 2 };
        Assert.Equal(new("ScaleDown", 3, 2, "Stabilization", 0, 8, 5, 1), Record(step));
        var final = Decide(2, 0) with { Application = "Accepted", AcceptedReplicas = 1 };
        var summary = Record(final);
        Assert.Equal(new("ScaleDown", 2, 1, "Minimum", 0, 8, Minimum: 1), summary);
        _fixture.Time.Now = _fixture.Time.Now.AddSeconds(1);
        Assert.Equal(summary, Record(Decide(1, 0)));
        _fixture.Time.Now = _fixture.Time.Now.AddSeconds(3);
        Assert.Equal(new("Stable", 1, 1, "Minimum", 0, 8, Minimum: 1), _fixture.Diagnostics.GetSummaries()[_fixture.Name]);
    }

    [Fact]
    public void PolicyPeriodIsOnlyShownWhenKnownAndMalformedPoliciesCannotBreakDiagnostics()
    {
        var decision = Decide(1, 18) with { Reasons = [new("PolicyLimited", "")] };
        var policy = new ScalePolicy(ScalePolicyType.Pods, 1, 7);
        ScaleConfig Configure(IList<ScalePolicy>? policies) => new()
        {
            Behavior = new() { ScaleUp = new() { Policies = policies! } }
        };
        Assert.Equal(7, ScalingSummary.From(decision, Configure([policy])).WindowSeconds);
        foreach (var config in new[] { Configure(null), Configure([null!]), Configure([policy, null!]),
            Configure([policy, policy with { PeriodSeconds = 12 }]), new() { Behavior = new() { ScaleUp = null! } } })
        {
            _fixture.Diagnostics.Record(decision, config);
            Assert.Null(_fixture.Diagnostics.GetSummaries()[_fixture.Name].WindowSeconds);
        }
    }

    [Fact]
    public void SummariesExcludeFreeTextAndExpireWithTheLeaderSessionOrFunction()
    {
        var store = _fixture.Diagnostics;
        string session = store.Session;
        var decision = Decide(1, 18) with
        {
            Triggers = [new(0, "http_demand", "private-source", "private-query", "AverageValue", 8,
                "Valid", 18, 3, Detail: "private-detail")],
            Reasons = [new("private-code", "private-message")],
            Minimum = null
        };
        Assert.Equal(new("Pending", 1, 3, "Metrics"), Record(decision));
        _fixture.Time.Now = _fixture.Time.Now.AddSeconds(11);
        Assert.Empty(store.GetSummaries());
        Record(decision);
        store.Retain(new HashSet<string>());
        Assert.Empty(store.GetSummaries());
        Record(decision);
        store.SetLeadership(false);
        Assert.Empty(store.GetSummaries());
        store.SetLeadership(true);
        store.Record(decision, _config, session);
        Assert.Empty(store.GetSummaries());
    }
}
