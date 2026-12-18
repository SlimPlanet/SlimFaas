using Moq;
using SlimFaas.Kubernetes;

namespace SlimFaas.Tests.Scaling;

public sealed class AdmissionScalingTests
{
    private static readonly AdmissionPolicy Policy = new() { Sync = new(AdmissionMode.Local) };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reductions_wait_for_current_history_while_wake_remains_available(bool withAdmission)
    {
        var fixture = new ScalingTestFixture();
        await fixture.SetFunctions(functions: [
            new(fixture.Name, "default", [], new(), 1, Admission: withAdmission ? Policy : null),
            new("wake", "default", [], new(), 0)
        ]);
        fixture.Http.SetTickLastCall("wake", fixture.Time.Now.Ticks);
        using var leader = new CancellationTokenSource();
        using var quorum = new CancellationTokenSource();
        fixture.Http.ConfirmView([fixture.Name], leader.Token, quorum.Token);
        quorum.Cancel();
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "wake" && r.Replicas > 0)));
        fixture.Http.ConfirmView([fixture.Name], leader.Token, default);
        leader.Cancel();
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Http.ConfirmView(["wake"], default, default);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Http.InvalidateView();
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas == 0)), Times.Never);
        fixture.Http.ConfirmView([fixture.Name, "wake"], default, default);
        var preview = await fixture.Simulation.SimulateAsync(new(fixture.Name), default);
        Assert.Equal(0, preview.Current.Target);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == fixture.Name && r.Replicas == 0)), Times.Once);
    }

    [Theory]
    [InlineData(0, true, 1)]
    [InlineData(2, true, 2)]
    [InlineData(2, false, 0)]
    public async Task Preview_matches_live_http_demand(int replicas, bool work, int target)
    {
        var fixture = new ScalingTestFixture();
        await fixture.SetFunctions(functions: [new(fixture.Name, "default", [], new(), replicas, Admission: Policy)]);
        var load = fixture.Admission.Load(fixture.Name);
        if (replicas == 0) Assert.NotNull(load.TryWait(1));
        else if (work) load.StartDefault();
        var preview = await fixture.Simulation.SimulateAsync(new(fixture.Name), default);
        Assert.Equal(target, preview.Current.Target);
        Assert.Equal(target, preview.Simulated.Target);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas == target)),
            replicas == target ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task Service_routing_only_excludes_the_incompatible_function_on_every_refresh()
    {
        var fixture = new ScalingTestFixture();
        fixture.Options.Value.BaseFunctionUrl = "http://{function}:80";
        var invalid = new DeploymentInformation("B", "default", [], new(), 1, Admission: Policy);
        foreach (string ip in new[] { "10.0.0.1", "10.0.0.2" })
        {
            var pod = new PodInformation("a", true, true, ip, "A", [80]);
            await fixture.SetFunctions(functions: [invalid, new("A", "default", [pod], new(), 1)]);
            var found = Assert.Single(fixture.Replicas.Deployments.Functions);
            Assert.Equal("A", found.Deployment);
            Assert.Equal(ip, Assert.Single(found.Pods).Ip);
        }
    }

    private sealed class PausedProvider : IScalerProvider
    {
        internal readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IScalerProvider? Other;
        public async ValueTask<ScalerResult> GetAsync(ScalerContext context, CancellationToken cancellationToken)
        {
            if (context.Function != "slow" && Other is not null) return await Other.GetAsync(context, cancellationToken);
            Paused.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return new(ScalerState.Valid, 0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scaling_observes_streams_reported_while_another_provider_is_paused(bool streaming)
    {
        var provider = new PausedProvider();
        var fixture = new ScalingTestFixture(provider: provider);
        await fixture.SetFunctions(functions: [
            new("slow", "default", [], new(), 1, Scale: fixture.Config),
            new("worker", "default", [], new(), 2, Admission: Policy)
        ]);
        var report = new AdmissionReport("gateway", [], 1, 0, 1, 1, fixture.Admission.Now, true);
        fixture.Admission.Exchange(report, 1);
        var cycle = fixture.Replicas.CheckScaleAsync("default");
        await provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (streaming)
            fixture.Admission.Exchange(report with { Reset = false, Sequence = 2,
                Demand = new() { ["worker"] = new(0, 1) } }, 1);
        provider.Resume.SetResult();
        await cycle.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "worker" && r.Replicas < 2)),
            streaming ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task Losing_the_original_leadership_during_evaluation_prevents_every_write()
    {
        var provider = new PausedProvider();
        var fixture = new ScalingTestFixture(provider: provider);
        using var leader = new CancellationTokenSource();
        Task Refresh() => fixture.SetFunctions(functions: [
            new("slow", "default", [], new(), 1, Scale: fixture.Config),
            new("worker", "default", [], new(), 2, Admission: Policy)
        ]);
        await Refresh();
        var pass = fixture.Replicas.CheckScaleAsync("default", leader.Token);
        await provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(3));
        leader.Cancel();
        await Refresh();
        provider.Resume.SetResult();
        await pass.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.IsAny<ReplicaRequest>()), Times.Never);
    }

    [Theory]
    [InlineData(true, false, false, false, 20)]
    [InlineData(true, false, false, false, 0)]
    [InlineData(true, false, false, false, null)]
    [InlineData(false, true, false, false, null)]
    [InlineData(false, false, true, false, null)]
    [InlineData(false, false, false, true, null)]
    [InlineData(false, false, false, false, null)]
    public async Task External_demand_survives_unrelated_churn_but_expired_zero_cannot_reduce(
        bool waking, bool shorterInterval, bool elapsed, bool unavailable, int? newer)
    {
        var provider = new PausedProvider();
        var fixture = new ScalingTestFixture(provider: provider);
        provider.Other = new PrometheusScalerProvider(new(fixture.Metrics, TimeSpan.FromSeconds(6)), fixture.Sources);
        fixture.Config = fixture.Config with { ScrapeIntervalMilliseconds = 5000 };
        fixture.Scrape(waking ? 20 : 0);
        fixture.Time.Now = fixture.Time.Now.AddSeconds(6);
        Task Refresh(string version) => fixture.SetFunctions(functions: [
            new(fixture.Name, "default", [], new(), waking ? 0 : 2, Scale: fixture.Config, ResourceVersion: version),
            new("slow", "default", [new("pod", true, version == "2", "10.0.0.1", "slow", [80])], new(), 1, Scale: fixture.Config)
        ]);
        await Refresh("1");
        var pass = fixture.Replicas.CheckScaleAsync("default");
        await provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (unavailable || waking)
        {
            fixture.Time.Now = fixture.Time.Now.AddSeconds(1);
            var source = ExternalMetricsSource.Resolve("default", waking ? "other" : fixture.Name, fixture.Config, "jobs")!;
            if (newer is { } sample) fixture.Scrape(sample);
            else fixture.Sources.Record(source, ScalerState.Unavailable, fixture.Time.Now.ToUnixTimeSeconds());
        }
        if (shorterInterval) fixture.Config = fixture.Config with { ScrapeIntervalMilliseconds = 1000 };
        if (elapsed) fixture.Time.Now = fixture.Time.Now.AddSeconds(9);
        await Refresh(waking ? "2" : "1");
        provider.Resume.SetResult();
        await pass.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == fixture.Name &&
            (waking ? r.Replicas > 0 : r.Replicas < 2))), shorterInterval || elapsed || unavailable || newer == 0 ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task Repeated_equivalent_discovery_during_a_slow_evaluation_still_wakes_a_waiting_function()
    {
        var provider = new PausedProvider();
        var fixture = new ScalingTestFixture(provider: provider);
        Task Refresh() => fixture.SetFunctions(functions: [
            new("slow", "default", [], new(), 1, Scale: fixture.Config),
            new("worker", "default", [], new(), 0, Admission: Policy)
        ]);
        await Refresh();
        var cycle = fixture.Replicas.CheckScaleAsync("default");
        await provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotNull(fixture.Admission.Load("worker").TryWait(1));
        for (int i = 0; i < 4; i++) await Refresh();
        provider.Resume.SetResult();
        await cycle.WaitAsync(TimeSpan.FromSeconds(3));
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r =>
            r.Deployment == "worker" && r.Replicas > 0)), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Inventory_published_during_evaluation_or_scale_write_is_preserved(bool duringEvaluation)
    {
        var provider = new PausedProvider();
        var fixture = new ScalingTestFixture(provider: provider);
        var leader = new PodInformation("leader", true, true, "10.0.0.1", "slimfaas", [80]);
        var snapshot = new DeploymentsInformations([
            new("slow", "default", [], new(), 1, Scale: fixture.Config),
            new("worker", "default", [], new(), 2, Admission: Policy)], new(1, [leader]), []);
        fixture.Kubernetes.Setup(k => k.ListFunctionsAsync(It.IsAny<string>(), It.IsAny<DeploymentsInformations>()))
            .ReturnsAsync(() => snapshot);
        await fixture.Replicas.SyncDeploymentsAsync("default");
        fixture.Admission.Retain(fixture.Replicas.Deployments, 1, "leader");
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!duringEvaluation)
        {
            provider.Resume.SetResult();
            fixture.Kubernetes.Setup(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "worker")))
                .Returns(async (ReplicaRequest r) =>
                {
                    writing.TrySetResult();
                    await resume.Task;
                    return r;
                });
        }
        var cycle = fixture.Replicas.CheckScaleAsync("default");
        await (duringEvaluation ? provider.Paused.Task : writing.Task).WaitAsync(TimeSpan.FromSeconds(3));
        snapshot = snapshot with { SlimFaas = new(2, [leader, leader with { Name = "C", Ip = "10.0.0.2" }]) };
        await fixture.Replicas.SyncDeploymentsAsync("default");
        provider.Resume.TrySetResult();
        resume.SetResult();
        await cycle.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains(fixture.Replicas.Deployments.SlimFaas.Pods, p => p.Name == "C");
        if (duringEvaluation)
            fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "worker" && r.Replicas < 2)), Times.Never);
    }

    [Fact]
    public async Task New_gateway_blocks_downscale_between_inventory_publication_and_retention()
    {
        var fixture = new ScalingTestFixture();
        var leader = new PodInformation("leader", true, true, "10.0.0.1", "slimfaas", [80]);
        var snapshot = new DeploymentsInformations([new("worker", "default", [], new(), 2, Admission: Policy)],
            new(1, [leader]), []);
        fixture.Admission.Retain(snapshot, 1, "leader");
        fixture.Kubernetes.Setup(k => k.ListFunctionsAsync(It.IsAny<string>(), It.IsAny<DeploymentsInformations>()))
            .ReturnsAsync(snapshot with { SlimFaas = new(2, [leader, leader with { Name = "C", Ip = "10.0.0.2" }]) });
        await fixture.Replicas.SyncDeploymentsAsync("default");
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.IsAny<ReplicaRequest>()), Times.Never);
        fixture.Admission.Retain(fixture.Replicas.Deployments, 1, "leader");
        Assert.True(fixture.Admission.Incomplete);
        var missing = await fixture.Simulation.SimulateAsync(new("worker"), default);
        Assert.Equal(2, missing.Current.Target);
        fixture.Admission.Exchange(new("C", [], 1, 0, 1, 1, fixture.Admission.Now, true), 1);
        var complete = await fixture.Simulation.SimulateAsync(new("worker"), default);
        Assert.True(complete.Current.Target < 2);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas < 2)), Times.Once);
    }

    [Fact]
    public async Task Accepted_http_only_scale_up_consumes_the_period_budget()
    {
        var fixture = new ScalingTestFixture();
        var config = new ScaleConfig
        {
            ReplicaMax = 20, Behavior = new() { ScaleUp = new() { Policies = [new(ScalePolicyType.Pods, 1, 60)] } }
        };
        await fixture.SetFunctions(functions: [new(fixture.Name, "default", [], new(), 1, Admission: Policy, Scale: config)]);
        for (int i = 0; i < 80; i++) fixture.Admission.Load(fixture.Name).StartDefault();
        for (int i = 0; i < 2; i++)
        {
            fixture.Time.Now = DateTimeOffset.FromUnixTimeSeconds(1000 + i);
            await fixture.Replicas.CheckScaleAsync("default");
            Assert.Equal(2, fixture.Replicas.Deployments.Functions[0].Replicas);
        }
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.IsAny<ReplicaRequest>()), Times.Once);
    }
}
