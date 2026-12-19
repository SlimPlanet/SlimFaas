using System.Collections.Immutable;
using Moq;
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

    private readonly SlimDataState _data = new(
        ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
        ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
        ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);

    private async Task RefreshBudget(int replicas, int limit, int executing, bool allowSync = true, int extraLimit = 0)
    {
        var worker = Worker(replicas);
        await _fixture.SetFunctions(functions: [worker]);
        for (int i = 0; i < replicas; i++)
            Publish(worker, i == 0 ? limit : extraLimit, i, eligible: allowSync);
        var budget = new HttpBudget
        {
            Maximum = worker.NumberParallelRequest,
            Pods = worker.Pods.Select((p, index) => new PodBudget(p.Ip, p.Uid!, index == 0 ? limit : extraLimit,
                allowSync && (index == 0 ? limit : extraLimit) > 0, (index == 0 ? limit : extraLimit) > 0)).ToArray()
        };
        for (int i = 0; i < executing; i++) budget.Grants.Add(new("gateway", "uid-1", "10.0.0.1", $"grant-{i}"));
        HttpAdmissionStore.Save(_data, worker.Deployment, budget);
        _fixture.Admission.ReadQueues = _data.CapturePayload;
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

    [Theory]
    [InlineData("uncertain-sync", 10, 2)]
    [InlineData("uncertain-async", 10, 2)]
    [InlineData("durable-stream", 10, 2)]
    [InlineData("uncertain-sync", 4, 1)]
    public async Task Strict_should_use_the_same_charges_as_admission(string kind, int maximum, int expected)
    {
        var worker = Worker() with { NumberParallelRequest = maximum };
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 4);
        var data = new SlimDataState(
            ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
            ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
            ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
        var budget = new HttpBudget { Maximum = maximum, Pods = [new("10.0.0.1", "uid-1", 4, true, true)] };
        DurableStreamMutationResult Apply(DurableStreamAction action) =>
            DurableStreamStore.Apply(new()
            {
                Action = action, Stream = "orders", Function = _fixture.Name, NewId = Guid.NewGuid().ToString("N"),
                NowTicks = _fixture.Time.Now.Ticks, Owner = "node", Replica = "10.0.0.1", MaximumParallel = maximum, MaximumPerReplica = 10
            }, data);
        if (kind == "durable-stream")
        {
            _fixture.StreamDemand.SetReader(data.CapturePayload);
            Apply(DurableStreamAction.Configure);
            Apply(DurableStreamAction.Subscribe);
            for (int i = 0; i < 4; i++) Apply(DurableStreamAction.Append);
            for (int i = 0; i < 4; i++) Assert.NotNull(Apply(DurableStreamAction.Reserve).Delivery);
            Assert.Equal(4, _fixture.StreamDemand.Capture()[_fixture.Name]);
        }
        else
        {
            for (int i = 0; i < 4; i++)
            {
                if (kind == "uncertain-sync") budget.Grants.Add(new("peer", "uid-1", "10.0.0.1", $"grant-{i}", true));
                else budget.SetTransport(new("", "uid-1", "10.0.0.1", $"proof-{i}", true));
            }
        }
        HttpAdmissionStore.Save(data, worker.Deployment, budget);
        _fixture.Admission.ReadQueues = data.CapturePayload;
        Assert.Empty(HttpAdmission.Candidates(data.CapturePayload(), worker.Deployment, budget,
            _fixture.Admission.Clock.GetUtcNow().Ticks, false, out _));
        Load(0, 3);
        await Pass();
        Assert.Equal(expected, (await Pass()).Target);
    }

    [Theory]
    [InlineData(HttpDemandMode.Auto, 1, 0, 5, 2)]
    [InlineData(HttpDemandMode.Auto, 0, 1, 5, 2)]
    [InlineData(HttpDemandMode.Auto, 3, 3, 5, 2)]
    [InlineData(HttpDemandMode.Auto, 0, 1, 4, 1)]
    [InlineData(HttpDemandMode.Static, 1, 0, 5, 2)]
    public async Task Local_has_a_separate_budget_per_gateway(HttpDemandMode mode, int localWaiting,
        int remoteWaiting, int remoteExecuting, int expected)
    {
        var worker = Worker() with
        {
            Admission = _policy with { Sync = new(AdmissionMode.Local) },
            Scale = new() { HttpDemand = mode }
        };
        var leader = new PodInformation("leader", true, true, "10.0.1.1", "slimfaas", [80]);
        var peer = leader with { Name = "peer", Ip = "10.0.1.2" };
        var inventory = new DeploymentsInformations([worker], new(2, [leader, peer]), []);
        _fixture.Kubernetes.Setup(k => k.ListFunctionsAsync(It.IsAny<string>(), It.IsAny<DeploymentsInformations>()))
            .ReturnsAsync(inventory);
        await _fixture.Replicas.SyncDeploymentsAsync("default");
        _fixture.Admission.Retain(inventory, 0, "leader");
        Publish(worker, 5);
        var load = _fixture.Admission.Load(_fixture.Name);
        for (int i = 0; i < 5; i++) Assert.NotNull(load.TryStart(worker, _fixture.Admission));
        Assert.Null(load.TryStart(worker, _fixture.Admission));
        _fixture.Admission.Exchange(new("peer", new() { [worker.Deployment] = new(remoteWaiting, remoteExecuting) },
            0, 0, 1, 1, _fixture.Admission.Now, true), 0);
        Assert.False(_fixture.Admission.Incomplete);
        Load(0, localWaiting);
        await Pass();
        var decision = await Pass();
        Assert.Equal(5 + remoteExecuting + localWaiting + remoteWaiting, Assert.Single(decision.Triggers).Value);
        var two = Worker(2) with { Admission = worker.Admission };
        Publish(two, 5, 1);
        Assert.Equal("uid-2", load.TryStart(two, _fixture.Admission)?.Uid);
        Assert.Equal(expected, decision.Target);
    }

    [Fact]
    public async Task Preview_zero_should_match_the_real_wake_up()
    {
        var worker = Worker();
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 0);
        Load(0, 7);
        Assert.Equal(1, (await Pass()).Target);
        var preview = await _fixture.Simulation.SimulateAsync(new(_fixture.Name, CurrentReplicas: 0), default);
        Assert.Equal(2, preview.Current.RawTarget);
        var starting = await _fixture.Simulation.SimulateAsync(new(_fixture.Name, CurrentReplicas: 3), default);
        Assert.Equal(3, starting.Simulated.RawTarget);
        Assert.Equal(3, starting.Simulated.Target);
        await _fixture.SetFunctions(functions: [Worker(0)]);
        var atZero = await Pass();
        Assert.Equal(1, atZero.RawTarget);
        Assert.Equal(atZero.RawTarget, preview.Simulated.RawTarget);
        Assert.Equal(atZero.Target, preview.Simulated.Target);
    }

    [Fact]
    public async Task Persistent_zero_should_get_one_probe_across_bursts()
    {
        var load = _fixture.Admission.Load(_fixture.Name);
        var worker = Worker();
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 0);
        for (int burst = 0; burst < 4; burst++)
        {
            var waiter = load.TryWait(1);
            Assert.NotNull(waiter);
            Assert.Equal(worker.Replicas, (await Pass()).Target);
            Assert.Equal(2, (await Pass()).Target);
            if (burst == 0)
            {
                worker = Worker(2);
                await _fixture.SetFunctions(functions: [worker]);
                Publish(worker, 0, 1);
            }
            load.StopWaiting(waiter);
            _fixture.Time.Now = _fixture.Time.Now.AddSeconds(20);
            for (int i = 0; i < worker.Pods.Count; i++) Publish(worker, 0, i);
            Assert.Equal(2, (await Pass()).Target);
        }

        // A fresh positive observation during an idle period allows a later probe.
        Publish(worker, 4, 1);
        await Pass();
        Publish(worker, 0, 1);
        Assert.NotNull(load.TryWait(1));
        Assert.Equal(2, (await Pass()).Target);
        Assert.Equal(3, (await Pass()).Target);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_async_delivery_between_bursts_does_not_reopen_sync_admission(bool queueBetweenBursts)
    {
        var load = _fixture.Admission.Load(_fixture.Name);
        var targets = new List<int>();
        int replicas = 1;
        string key = "Queue:" + _fixture.Name;
        for (int i = 0; i < 4; i++)
        {
            await RefreshBudget(replicas, 4, 0, allowSync: false, extraLimit: 4);
            var waiter = load.TryWait(1);
            Assert.NotNull(waiter);
            await Pass();
            replicas = (await Pass()).Target;
            targets.Add(replicas);
            load.StopWaiting(waiter);
            _fixture.Time.Now = _fixture.Time.Now.AddSeconds(20);
            await RefreshBudget(replicas, 4, 0, allowSync: false, extraLimit: 4);
            if (queueBetweenBursts)
                _data.SetQueue(key, IndexedQueue.Empty.Set(new QueueElement(default, $"job-{i}", _fixture.Admission.Clock.GetUtcNow().Ticks, 30, [], [], [])));
            Assert.Equal(replicas, (await Pass()).Target);
            _data.SetQueue(key, IndexedQueue.Empty);
            Assert.Equal(replicas, (await Pass()).Target);
        }
        Assert.Equal([2, 2, 2, 2], targets);
    }

    [Fact]
    public async Task A_dispatchable_queue_item_does_not_turn_closed_sync_waiters_into_queue_pressure()
    {
        await RefreshBudget(1, 4, 0, allowSync: false);
        Load(0, 9);
        var job = new QueueElement(default, "job", _fixture.Admission.Clock.GetUtcNow().Ticks, 30, [], [], []);
        _data.SetQueue("Queue:" + _fixture.Name, IndexedQueue.Empty.Set(job));
        Assert.Equal(1, (await Pass()).Target);
        Assert.Equal(2, (await Pass()).Target);

        await RefreshBudget(2, 4, 0, allowSync: false, extraLimit: 4);
        Assert.Equal(2, (await Pass()).Target);
        Assert.Equal(2, (await Pass()).Target);
    }

    [Fact]
    public async Task A_replacement_at_the_same_replica_count_keeps_the_initial_probe_available()
    {
        await RefreshBudget(1, 0, 0);
        Load(0, 1);
        Assert.Equal(1, (await Pass()).Target);
        Assert.Equal(2, (await Pass()).Target);

        // The extra replica never became ready and the original pod was replaced.
        var worker = Worker();
        worker.Pods[0] = worker.Pods[0] with { Uid = "replacement" };
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 0);
        var limited = await Pass();
        Assert.Equal(2, limited.RawTarget);
        Assert.Equal(1, limited.Target); // The earlier increase spent the 15-second scaling budget.
        _fixture.Time.Now = _fixture.Time.Now.AddSeconds(20);
        Assert.Equal(2, (await Pass()).Target);
    }

    [Fact]
    public async Task Identical_strict_rules_share_the_same_probe_when_the_request_type_changes()
    {
        var worker = Worker() with { Admission = _policy with { Async = new(true) } };
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 0);
        var load = _fixture.Admission.Load(_fixture.Name);
        var waiter = load.TryWait(1);
        Assert.NotNull(waiter);
        Assert.Equal(1, (await Pass()).Target);
        Assert.Equal(2, (await Pass()).Target);
        load.StopWaiting(waiter);

        worker = Worker(2) with { Admission = worker.Admission };
        await _fixture.SetFunctions(functions: [worker]);
        Publish(worker, 0, 1);
        var job = new QueueElement(default, "job", _fixture.Admission.Clock.GetUtcNow().Ticks, 30, [], [], []);
        _data.SetQueue("Queue:" + _fixture.Name, IndexedQueue.Empty.Set(job));
        _fixture.Admission.ReadQueues = _data.CapturePayload;
        Assert.Equal(2, (await Pass()).Target);
        Assert.Equal(2, (await Pass()).Target);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Zero_capacity_additions_do_not_expand_when_the_busy_worker_fluctuates(bool fluctuate)
    {
        Load(4, 1);
        await RefreshBudget(1, 4, 4);
        Assert.Equal(1, (await Pass()).Target);
        int replicas = (await Pass()).Target;
        var targets = new List<int> { replicas };
        for (int i = 0; i < 3; i++)
        {
            _fixture.Time.Now = _fixture.Time.Now.AddSeconds(20);
            await RefreshBudget(replicas, fluctuate ? 3 : 4, 4);
            Assert.Equal(replicas, (await Pass()).Target);
            await RefreshBudget(replicas, 4, 4);
            replicas = (await Pass()).Target;
            targets.Add(replicas);
        }
        Assert.Equal([2, 2, 2, 2], targets);
    }

    [Fact]
    public async Task Independent_bursts_on_busy_worker_do_not_expand_when_added_workers_never_help()
    {
        var load = _fixture.Admission.Load(_fixture.Name);
        Load(4, 0);
        int replicas = 1;
        var targets = new List<int>();
        for (int i = 0; i < 4; i++)
        {
            await RefreshBudget(replicas, 4, 4);
            var waiter = load.TryWait(1);
            Assert.NotNull(waiter);
            await Pass();
            replicas = (await Pass()).Target;
            targets.Add(replicas);
            load.StopWaiting(waiter);
            _fixture.Time.Now = _fixture.Time.Now.AddSeconds(20);
            await RefreshBudget(replicas, 4, 4);
            Assert.Equal(replicas, (await Pass()).Target);
        }
        Assert.Equal([2, 2, 2, 2], targets);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_new_busy_worker_contributes_even_if_the_first_worker_loses_slots(int first)
    {
        var load = _fixture.Admission.Load(_fixture.Name);
        Load(4, 0);
        var waiters = Enumerable.Range(0, 3).Select(_ => load.TryWait(3)!).ToArray();
        await RefreshBudget(1, 4, 4);
        Assert.Equal(1, (await Pass()).Target);
        Assert.Equal(2, (await Pass()).Target);
        await RefreshBudget(2, first, 4, extraLimit: 2);
        var budget = HttpAdmissionStore.Read(_data.CapturePayload(), _fixture.Name)!;
        for (int i = 0; i < 2; i++)
        {
            load.StopWaiting(waiters[i]);
            load.StartDefault();
            budget.Grants.Add(new("gateway", "uid-2", "10.0.0.2", $"second-{i}"));
        }
        HttpAdmissionStore.Save(_data, _fixture.Name, budget);
        Assert.Empty(HttpAdmission.Candidates(_data.CapturePayload(), _fixture.Name, budget,
            _fixture.Admission.Clock.GetUtcNow().Ticks, false, out _));
        Assert.Equal(7, _fixture.Admission.Demand(_fixture.Name).Total);
        _fixture.Time.Now = _fixture.Time.Now.AddSeconds(20);
        await Pass();
        var decision = await Pass();
        var detail = Assert.Single(decision.Triggers).Detail;
        Assert.True(decision.Target == 3, $"Expected 3 replicas, got {decision.Target}. {detail}");
    }
}
