using System.Collections.Immutable;
using SlimData;
using SlimFaas.Kubernetes;
using SlimFaas.Scaling;

namespace SlimFaas.Tests.Scaling;

public sealed class HttpCapacityTests
{
    private readonly ScalingTestFixture _fixture = new();
    private readonly AdmissionPolicy _policy = new()
    {
        Sync = new(AdmissionMode.Strict),
        Shared = new() { MaxConcurrencyQuery = "max(limit)", Rules = [new("max(depth)", 5, 1)] }
    };

    private DeploymentInformation Worker(int count = 1, ScaleConfig? scale = null) =>
        new(_fixture.Name, "default", Enumerable.Range(1, count).Select(i =>
            new PodInformation($"pod-{i}", true, true, $"10.0.0.{i}", _fixture.Name, [80])
            {
                Uid = $"uid-{i}",
                Annotations = new Dictionary<string, string> { ["prometheus.io/scrape"] = "true", ["prometheus.io/port"] = "80" }
            }).ToArray(), new(), count, EndpointReady: true, Scale: scale, Admission: _policy);

    private void Publish(DeploymentInformation worker, int? limit, int index = 0, bool eligible = true, long age = 0)
    {
        var pod = worker.Pods[index];
        Assert.True(_fixture.Admission.PublishLocal(new(worker.Deployment, pod.Uid!, 0, 0,
            _fixture.Admission.Now - age, 5000, limit, eligible, false, _policy.Shared.Version, pod.MetricsTarget())));
    }

    private void Load(int executing, int waiting)
    {
        var load = _fixture.Admission.Load(_fixture.Name);
        for (int i = 0; i < executing; i++) load.StartDefault();
        for (int i = 0; i < waiting; i++) Assert.NotNull(load.TryWait(waiting));
    }

    private async Task<ScalingDecision> Pass()
    {
        await _fixture.Replicas.CheckScaleAsync("default");
        return _fixture.State().Decision!;
    }

    [Fact]
    public async Task Sustained_wait_uses_the_four_reported_slots_and_preview_cannot_advance_confirmation()
    {
        var worker = Worker();
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 4);
        Load(4, 3);
        for (int i = 0; i < 2; i++)
            Assert.Equal(1, (await _fixture.Simulation.SimulateAsync(new(_fixture.Name), default)).Current.Target);
        Assert.Equal(1, (await Pass()).Target);
        var preview = await _fixture.Simulation.SimulateAsync(new(_fixture.Name), default);
        Assert.Equal(2, preview.Current.Target);
        Assert.Equal(2, preview.Simulated.Target);
        Assert.Equal(1, (await _fixture.Simulation.SimulateAsync(new(_fixture.Name, ReplicaMax: 1), default)).Simulated.Target);
        var live = await Pass();
        Assert.Equal(2, live.Target);
        var signal = Assert.Single(live.Triggers);
        Assert.Equal("http_demand", signal.Metric);
        Assert.Equal(7, signal.Value);
        Assert.Equal(2, signal.RawTarget);
        Assert.Contains("4 eligible slots", signal.Detail, StringComparison.Ordinal);
        Assert.Equal(signal.Detail, Assert.Single(preview.Simulated.Triggers).Detail);
        Assert.Equal(2, _fixture.Replicas.Deployments.Functions[0].Replicas);
        Assert.Equal(2, (await Pass()).Target);
    }

    [Theory]
    [InlineData(2, 8, 1, 2)]
    [InlineData(2, 8, 3, 3)]
    [InlineData(2, 20, 4, 3)]
    [InlineData(0, 9, 0, 2)]
    public async Task Heterogeneous_limits_are_summed_and_capped_per_worker(int first, int second, int waiting, int target)
    {
        var worker = Worker(2) with { NumberParallelRequest = 100 };
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, first);
        Publish(worker, second, 1);
        Load(9, waiting);
        await Pass();
        Assert.Equal(target, (await Pass()).Target);
    }

    [Fact]
    public async Task A_busy_pod_that_closes_does_not_consume_a_neighbours_free_slots()
    {
        var worker = Worker(2);
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 5);
        var load = _fixture.Admission.Load(_fixture.Name);
        for (int i = 0; i < 4; i++) Assert.NotNull(load.TryStart(worker, _fixture.Admission));
        Publish(worker, 5, eligible: false);
        Publish(worker, 3, 1);
        Load(0, 3);
        await Pass();
        Assert.Equal(2, (await Pass()).Target);
    }

    [Fact]
    public async Task Remote_strict_grants_do_not_occupy_another_workers_headroom()
    {
        var worker = Worker(2);
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 5, eligible: false);
        Publish(worker, 3, 1);
        var data = new SlimDataState(
            ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
            ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
            ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
        var budget = new HttpBudget { Maximum = 10 };
        for (int i = 0; i < 4; i++) budget.Grants.Add(new("peer", "uid-1", "10.0.0.1", $"grant-{i}"));
        HttpAdmissionStore.Save(data, worker.Deployment, budget);
        _fixture.Admission.ReadQueues = data.CapturePayload;
        _fixture.Admission.Exchange(new("peer", new() { [worker.Deployment] = new(0, 4) },
            0, 0, 1, 1, _fixture.Admission.Now, true), 0);
        Load(0, 3);
        await Pass();
        var trigger = Assert.Single((await Pass()).Triggers);
        Assert.Equal(7, trigger.Value);
        Assert.Equal(2, trigger.RawTarget);
    }

    [Fact]
    public async Task Function_budget_and_scaling_policies_limit_extra_capacity()
    {
        var worker = Worker(scale: new()
        {
            Behavior = new() { ScaleUp = new() { Policies = [new(ScalePolicyType.Pods, 1, 60)] } }
        });
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 4);
        Load(4, 96);
        await Pass();
        var decision = await Pass();
        Assert.Equal(3, decision.RawTarget);
        Assert.Equal(2, decision.Target);
    }

    [Fact]
    public async Task Missing_stale_or_invalid_data_and_a_term_change_interrupt_confirmation()
    {
        var worker = Worker();
        await _fixture.SetFunctions(functions: [worker]);
        Load(4, 3);
        Assert.Equal(1, (await Pass()).Target);
        Publish(worker, 4);
        Assert.Equal(1, (await Pass()).Target);
        Publish(worker, 4, age: 10000);
        Assert.Equal(1, (await Pass()).Target);
        Publish(worker, null);
        Assert.Equal(1, (await Pass()).Target);
        Publish(worker, 4);
        Assert.Equal(1, (await Pass()).Target);
        _fixture.Admission.ReadTerm = () => 1;
        Assert.Equal(1, (await Pass()).Target);
    }

    [Fact]
    public async Task A_closed_fleet_gets_one_probe_until_capacity_recovers()
    {
        var worker = Worker();
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 6, eligible: false);
        Load(0, 2);
        Assert.Equal(1, (await Pass()).Target);
        Assert.Equal(2, (await Pass()).Target);
        Assert.Equal(2, (await Pass()).Target);
        worker = Worker(2);
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 0, 1);
        for (int i = 0; i < 3; i++) Assert.Equal(2, (await Pass()).RawTarget);
        Publish(worker, 4, 1);
        Assert.Equal(2, (await Pass()).RawTarget);
    }

    [Fact]
    public async Task Strict_sync_and_durable_waiters_share_the_same_capacity_once()
    {
        var worker = Worker();
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 5);
        Load(4, 1);
        var queue = IndexedQueue.Empty;
        for (int i = 0; i < 2; i++)
            queue = queue.Set(new QueueElement(default, $"job-{i}", _fixture.Admission.Clock.GetUtcNow().Ticks, 30, [], [], []));
        _fixture.Admission.ReadQueues = () => new()
        {
            Indexes = ImmutableDictionary<string, IndexedQueue>.Empty.Add("Queue:" + worker.Deployment, queue)
        };
        await Pass();
        var trigger = Assert.Single((await Pass()).Triggers);
        Assert.Equal(7, trigger.Value);
        Assert.Equal(2, trigger.RawTarget);
    }

    [Theory]
    [InlineData(HttpDemandMode.Static)]
    [InlineData(HttpDemandMode.Disabled)]
    public async Task Operators_can_keep_static_scaling_or_remove_only_the_http_trigger(HttpDemandMode mode)
    {
        var config = FunctionMetadataParser.ParseScale(new Dictionary<string, string>
            { ["SlimFaas/Scale"] = $$"""{"HttpDemand":"{{mode}}"}""" });
        Assert.Equal(mode, config!.HttpDemand);
        var worker = Worker(scale: config);
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 4);
        Load(4, 3);
        await Pass();
        var decision = await Pass();
        Assert.Equal(1, decision.Target);
        if (mode == HttpDemandMode.Disabled) Assert.Empty(decision.Triggers);
        else Assert.Equal(1, Assert.Single(decision.Triggers).RawTarget);
        Assert.Equal(4, _fixture.Admission.Limit(worker, worker.Pods[0], false, out _));
    }

    [Fact]
    public async Task Disabled_preserves_explicit_scaling_and_protects_active_work()
    {
        var config = _fixture.Config with { HttpDemand = HttpDemandMode.Disabled };
        await _fixture.SetFunctions(functions: [Worker(2, config)]);
        Load(1, 0);
        _fixture.Scrape(0);
        Assert.Equal(2, (await Pass()).Target);
        _fixture.Scrape(30);
        Assert.Equal(3, (await Pass()).Target);
    }

    [Fact]
    public void Unknown_http_mode_is_rejected() =>
        Assert.Throws<FormatException>(() => FunctionMetadataParser.ParseScale(
            new Dictionary<string, string> { ["SlimFaas/Scale"] = """{"HttpDemand":99}""" }));
}
