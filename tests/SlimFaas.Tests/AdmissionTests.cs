using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SlimData;
using SlimFaas.Database;
using SlimFaas.Scaling;
using SlimFaas.Kubernetes;
using SlimFaas.Workers;

namespace SlimFaas.Tests;

public sealed class AdmissionTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Now = 10000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Now);
    }

    private static readonly PodInformation Pod = new("worker-1", true, true, "10.0.0.1", "worker", [80]) { Uid = "A" };
    private static DeploymentInformation Function(AdmissionMode mode, bool asyncMetrics = false) =>
        new("worker", "local", [Pod], new(), 1, EndpointReady: true, Admission: new()
        {
            Sync = new(mode), Async = new(asyncMetrics),
            Shared = new() { MaxConcurrencyQuery = "max(limit)", Rules = [new("max(depth)", 5, 1)] }
        });

    [Fact]
    public void Instant_policy_uses_parsed_selectors_after_escaped_quotes()
    {
        static AdmissionPolicy Policy(string query) => new() { Shared = new() { MaxConcurrencyQuery = query } };
        Assert.Throws<FormatException>(() => Policy("""max_over_time(depth{tenant="a\"b"}[30s])""").Validate());
        Policy("""max(depth{tenant="a\"[b"})""").Validate();
    }

    [Fact]
    public void Configuration_is_optional_and_static_limits_do_not_enable_scrapes()
    {
        var annotations = new Dictionary<string, string>();
        Assert.Null(FunctionMetadataParser.Parse(annotations, "worker").Admission);
        annotations["SlimFaas/Admission"] = """{"Sync":{"Mode":"Strict"}}""";
        var config = FunctionMetadataParser.Parse(annotations, "worker").Admission!;
        Assert.Equal([AdmissionMode.Default, AdmissionMode.Local, AdmissionMode.Strict], Enum.GetValues<AdmissionMode>());
        Assert.True(config.Strict);
        Assert.False(config.Collect);
        Assert.Equal(128, config.Sync.MaxPendingPerGateway);
        Assert.Null(config.Sync.MaxWaitSeconds);
        Assert.Equal(250, config.Shared.ScrapeMs.Pressure);
    }

    [Theory]
    [InlineData("""{"Sync":{"Mode":"StrictBatched"}}""")]
    [InlineData("""{"Sync":{"Mode":3}}""")]
    [InlineData("""{"Sync":{"Mode":"MetricsStrict"}}""")]
    [InlineData("""{"Sync":{"MaxWaitSeconds":0}}""")]
    [InlineData("""{"Shared":{"Rules":[{"Query":"max(x)","StopAt":1,"ResumeAt":2}]}}""")]
    [InlineData("""{"Shared":{"MaxConcurrencyQuery":"max("}}""")]
    [InlineData("""{"Shared":{"ScrapeMs":{"Pressure":0}}}""")]
    [InlineData("""{"Async":{"UseMetric":true}}""")]
    [InlineData("""{"Shared":{"MaxConcurrencyQuery":"rate(requests_total[30s])"}}""")]
    [InlineData("""{"Shared":{"Rules":[{"Query":"max_over_time(depth[60s])","StopAt":5,"ResumeAt":1}]}}""")]
    [InlineData("null")]
    public void Rejects_invalid_policy(string json) =>
        Assert.Throws<FormatException>(() => FunctionMetadataParser.Parse(
            new Dictionary<string, string> { ["SlimFaas/Admission"] = json }, "worker"));

    [Fact]
    public void Scale_metric_reuses_the_query_and_keeps_independent_pod_thresholds()
    {
        var annotations = new Dictionary<string, string>
        {
            ["SlimFaas/Scale"] = """{"Triggers":[{"MetricName":"kv","Query":"max(blocks)","Threshold":75}]}""",
            ["SlimFaas/Admission"] = """{"Sync":{"Mode":"Local"},"Shared":{"Rules":[{"ScaleMetric":"kv","StopAt":80,"ResumeAt":30}]}}"""
        };
        var metadata = FunctionMetadataParser.Parse(annotations, "worker");
        var shared = metadata.Admission!.Shared;
        var inline = new SharedAdmission { Rules = [new("max(blocks)", 80, 30)] };
        Assert.Equal(inline.Version, shared.Version);
        Assert.Equal(75, Assert.Single(metadata.Scale!.Triggers).Threshold);
        var evaluator = new PodEvaluator(shared);
        bool? Eligible(int blocks) => evaluator.Evaluate("worker", "A", 1, 1, 10000, 250,
            new Dictionary<string, double> { ["blocks"] = blocks }).Eligible;
        Assert.True(Eligible(30));
        Assert.True(Eligible(76));
        Assert.False(Eligible(80));
        Assert.False(Eligible(40));
        Assert.True(Eligible(30));

        annotations["SlimFaas/Scale"] = """{"Triggers":[{"MetricName":"kv","Query":"max(other)","Threshold":75}]}""";
        Assert.NotEqual(shared.Version, FunctionMetadataParser.Parse(annotations, "worker").Admission!.Shared.Version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"Triggers":[{"MetricName":"other","Query":"max(blocks)"}]}""")]
    [InlineData("""{"Triggers":[{"MetricName":"kv","Query":"max(x)"},{"MetricName":"kv","Query":"max(y)"}]}""")]
    [InlineData("""{"Triggers":[{"MetricName":"kv","Query":"max(blocks)","Source":"external"}]}""")]
    [InlineData("""{"Triggers":[{"MetricName":"kv","Query":"max_over_time(blocks[30s])"}]}""")]
    [InlineData("""{"Triggers":[{"MetricName":"kv","Query":""}]}""")]
    public void Scale_metric_requires_one_local_instant_query(string scale)
    {
        var annotations = new Dictionary<string, string>
        {
            ["SlimFaas/Scale"] = scale,
            ["SlimFaas/Admission"] = """{"Shared":{"Rules":[{"ScaleMetric":"kv","StopAt":80,"ResumeAt":30}]}}"""
        };
        Assert.Throws<FormatException>(() => FunctionMetadataParser.Parse(annotations, "worker"));
    }

    [Theory]
    [InlineData("""{"Shared":{"Rules":[{"ScaleMetric":"kv","Query":"max(x)","StopAt":80,"ResumeAt":30}]}}""")]
    [InlineData("""{"Shared":{"Rules":[{"ScaleMetric":"","StopAt":80,"ResumeAt":30}]}}""")]
    [InlineData("""{"Shared":{"Rules":[{"StopAt":80,"ResumeAt":30}]}}""")]
    public void Admission_rules_require_exactly_one_query_or_named_metric(string admission)
    {
        var annotations = new Dictionary<string, string>
        {
            ["SlimFaas/Scale"] = """{"Triggers":[{"MetricName":"kv","Query":"max(blocks)","Threshold":75},{"Query":"max(x)","Threshold":2}]}""",
            ["SlimFaas/Admission"] = admission
        };
        Assert.Throws<FormatException>(() => FunctionMetadataParser.Parse(annotations, "worker"));
    }

    [Fact]
    public void Rules_recover_independently_and_invalid_capacity_never_reuses_history()
    {
        var evaluator = new PodEvaluator(new()
        {
            MaxConcurrencyQuery = "max(limit)",
            Rules = [new("max(depth)", 5, 1), new("max(load)", 8, 2)]
        });
        PodSample Read(int depth, int load, double limit = 7) => evaluator.Evaluate("worker", "A", 1, 1, 10000, 250,
            new Dictionary<string, double> { ["limit"] = limit, ["depth"] = depth, ["load"] = load });
        Assert.True(Read(0, 0).Eligible);
        Assert.False(Read(5, 9).Eligible);
        Assert.False(Read(1, 4).Eligible);
        Assert.True(Read(3, 2).Eligible);
        Assert.Equal(0, Read(0, 0, 0).Capacity);
        Assert.Equal(int.MaxValue, Read(0, 0, int.MaxValue).Capacity);
        Assert.Null(Read(0, 0, (double)int.MaxValue + 1).Capacity);
        Assert.Null(Read(0, 0, double.BitDecrement(2)).Capacity);
        Assert.Null(Read(0, 0, double.BitIncrement(2)).Capacity);
        Assert.Null(Read(0, 0, 1.5).Capacity);
        Assert.Null(Read(0, 0, -1).Capacity);
        var partial = evaluator.Evaluate("worker", "A", 1, 2, 10100, 250, new Dictionary<string, double> { ["load"] = 0 });
        Assert.Null(partial.Eligible);
        Assert.Null(partial.Capacity);
    }

    [Theory]
    [InlineData(AdmissionMode.Strict, false, 7)]
    [InlineData(AdmissionMode.Strict, true, 0)]
    [InlineData(AdmissionMode.Local, false, 10)]
    [InlineData(AdmissionMode.Default, true, 0)]
    public void Per_path_eligibility_and_sample_lifetime(AdmissionMode mode, bool useMetrics, int expected)
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var f = Function(mode, useMetrics);
        var sample = new PodSample("worker", "A", 2, 9, clock.Now, 250, 7, false, true, f.Admission!.Shared.Version);
        Assert.True(state.Publish(sample));
        Assert.False(state.Publish(sample with { Sequence = 8, Eligible = true }));
        Assert.False(state.Publish(sample with { Term = 1, Sequence = 20 }));
        Assert.Equal(expected, state.Limit(f, Pod, true, out _));
        Assert.Equal(mode == AdmissionMode.Default ? 10 : 0, state.Limit(f, Pod, false, out _));
        Assert.True(state.Publish(sample with { Sequence = 10, Capacity = 12, Eligible = true }));
        Assert.Equal(10, state.Limit(f, Pod, false, out _));
        Assert.Null(state.Sample("worker", "B"));
        clock.Now += 499;
        Assert.False(state.Publish(sample with { Sequence = 10, TimestampMs = clock.Now }));
        Assert.NotNull(state.Sample("worker", "A"));
        clock.Now++;
        Assert.Null(state.Sample("worker", "A"));
        if (f.Admission!.Strict || useMetrics)
        {
            Assert.Equal(0, state.Limit(f, Pod, true, out _));
            state.Publish(sample with { Sequence = 11, Capacity = 0, TimestampMs = clock.Now, Eligible = true });
            Assert.Equal(0, state.Limit(f, Pod, true, out _));
        }
    }

    [Fact]
    public void Strict_claims_prioritize_the_oldest_waiters_and_cancellation_advances_the_window()
    {
        var load = new AdmissionState().Load("worker");
        var first = load.TryWait(3);
        var second = load.TryWait(3);
        var third = load.TryWait(3);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotNull(third);
        Assert.True(load.CanAttempt(first, 2));
        Assert.True(load.CanAttempt(second, 2));
        Assert.False(load.CanAttempt(third, 2));
        Assert.False(load.CanAttempt(null, 2));
        Assert.Null(load.TryWait(3));

        load.StopWaiting(first);
        Assert.True(load.CanAttempt(third, 2));
        Assert.False(load.CanAttempt(null, 2));
        load.StopWaiting(third);
        Assert.True(load.CanAttempt(null, 2));
        load.StopWaiting(second);
        Assert.Equal(0, load.Snapshot().Waiting);
    }

    [Fact]
    public void Local_completion_wakes_one_waiter_and_cancellation_passes_the_signal_to_the_next()
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var function = Function(AdmissionMode.Local);
        var sample = new PodSample("worker", "A", 1, 1, clock.Now, 250, 1, true, false,
            function.Admission!.Shared.Version);
        Assert.True(state.Publish(sample));
        var load = state.Load("worker");
        Assert.NotNull(load.TryStart(function, state));
        var first = load.TryWait(2)!;
        var second = load.TryWait(2)!;
        var head = load.ObserveLocalSlot(first.Value);
        var next = load.ObserveLocalSlot(second.Value);

        load.Finish("A");
        Assert.True(head.IsCompletedSuccessfully);
        Assert.False(next.IsCompleted);
        load.StopWaiting(first);
        Assert.True(next.IsCompletedSuccessfully);
        load.StopWaiting(second);
        Assert.Equal(0, load.Snapshot().Total);
    }

    [Fact]
    public void Only_a_new_sample_for_the_waiting_function_wakes_all_its_local_waiters()
    {
        var state = new AdmissionState();
        var load = state.Load("worker");
        var sample = new PodSample("worker", "A", 1, 1, state.Now, 250, 1, true, false);
        Assert.True(state.Publish(sample));
        var first = load.TryWait(2)!;
        var second = load.TryWait(2)!;
        var head = load.ObserveLocalSlot(first.Value);
        var next = load.ObserveLocalSlot(second.Value);
        Assert.False(state.Publish(sample));
        Assert.True(state.Publish(sample with { Function = "other" }));
        Assert.False(head.IsCompleted);
        Assert.False(next.IsCompleted);
        Assert.True(state.Publish(sample with { Sequence = 2, Capacity = 2 }));
        Assert.True(head.IsCompletedSuccessfully);
        Assert.True(next.IsCompletedSuccessfully);
        load.StopWaiting(first);
        load.StopWaiting(second);
    }

    [Fact]
    public void Single_pod_counters_are_atomic_and_queues_are_not_summed_across_peers()
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var f = Function(AdmissionMode.Local);
        var sample = new PodSample("worker", "A", 1, 1, clock.Now, 250, 7, true, false, f.Admission!.Shared.Version);
        state.Publish(sample);
        var load = state.Load("worker");
        Parallel.For(0, 50, _ => load.TryStart(f, state));
        Assert.Equal(7, load.Snapshot().Executing);
        var waiter = load.TryWait(1);
        Assert.NotNull(waiter);
        Assert.Null(load.TryWait(1));
        load.StopWaiting(waiter);
        load.Finish("A");
        var queue = IndexedQueue.Empty;
        long start = clock.GetUtcNow().Ticks;
        for (int i = 0; i < 4; i++)
            queue = queue.Set(new QueueElement(default, $"job-{i}", start, 30, [],
                i == 0 ? [new(start, "pop")] : [], []));
        state.ReadQueues = () => new()
        {
            Indexes = System.Collections.Immutable.ImmutableDictionary<string, IndexedQueue>.Empty.Add("Queue:worker", queue)
        };
        var peer = new AdmissionReport("gateway-2", new() { ["worker"] = new(1, 2) }, 1, 0, 1, 1, clock.Now, true);
        state.Exchange(peer, 1);
        Assert.Empty(state.Exchange(peer with { Cursor = 1, Sequence = 2 }, 1).Samples);
        Assert.Equal(new HttpDemand(4, 9), state.Demand("worker"));
        clock.Now += 3001;
        Assert.Equal(new HttpDemand(3, 7), state.Demand("worker"));
    }

    [Fact]
    public void Queued_attempt_transfers_its_charge_to_the_transport_at_the_deadline()
    {
        long start = new Clock().GetUtcNow().Ticks;
        long deadline = start + TimeSpan.TicksPerSecond;
        var queue = IndexedQueue.Empty.Set(new QueueElement(default, "job", start, 1, [],
            [new(start, "pop", reservedIp: Pod.Ip)], []));
        var payload = new SlimData.Commands.SlimDataPayload
        {
            Indexes = System.Collections.Immutable.ImmutableDictionary<string, IndexedQueue>.Empty.Add("Queue:worker", queue)
        };
        var budget = new HttpBudget { Maximum = 4 };
        budget.SetTransport(new("", "A", Pod.Ip, "proof", CountFromTicks: deadline));
        foreach (long now in new[] { deadline - 1, deadline })
        {
            var occupancy = HttpOccupancy.Capture(payload, "worker", budget, now);
            Assert.Equal(1, occupancy.Total());
            Assert.Equal(1, occupancy.OnPod("A", Pod.Ip));
            Assert.Equal(0, occupancy.OnPod("B", "10.0.0.2"));
        }
    }

    [Fact]
    public void Strict_waiters_only_propose_as_many_claims_as_free_slots()
    {
        var state = new AdmissionState();
        var load = state.Load("worker");
        var f = Function(AdmissionMode.Strict) with { NumberParallelRequest = 10 };
        state.Publish(new("worker", "A", 1, 1, state.Now, 5000, 7, true, false, f.Admission!.Shared.Version));
        var first = load.TryWait(2)!;
        var second = load.TryWait(2)!;
        Assert.NotNull(load.TryStart(f, state, waiting: true, available: 1));
        Assert.Null(load.TryStart(f, state, waiting: true, available: 1));
        Assert.Equal(new HttpDemand(2, 0), load.Snapshot());

        load.Finish("A", waiting: true);
        Assert.NotNull(load.TryStart(f, state, waiting: true, available: 1));
        Assert.NotNull(load.TryStart(f, state, waiting: true, available: 2));
        load.StopWaiting(first, confirmed: true);
        load.StopWaiting(second, confirmed: true);
        Assert.Equal(new HttpDemand(0, 2), load.Snapshot());
    }

    [Fact]
    public void A_pending_claim_moves_to_execution_without_duplicating_demand()
    {
        var state = new AdmissionState();
        var load = state.Load("worker");
        var f = Function(AdmissionMode.Local);
        state.Publish(new("worker", "A", 1, 1, state.Now, 5000, 7, true, false, f.Admission!.Shared.Version));
        var waiter = load.TryWait(1);
        Assert.NotNull(waiter);
        Assert.NotNull(load.TryStart(f, state, waiting: true));
        Assert.Equal(new HttpDemand(1, 0), load.Snapshot());
        load.StopWaiting(waiter, confirmed: true);
        Assert.Equal(new HttpDemand(0, 1), load.Snapshot());
        load.Finish("A");
        Assert.Equal(0, load.Snapshot().Total);
    }

    [Fact]
    public void Disappearing_label_sets_do_not_resurface_in_the_same_second()
    {
        var evaluator = new PodEvaluator(new() { MaxConcurrencyQuery = "max(limit)" });
        PodSample Read(long now, string key, int value) => evaluator.Evaluate("worker", "A", 1, now, now, 250,
            new Dictionary<string, double> { [key] = value });
        Assert.Equal(7, Read(10000, """limit{pool="old"}""", 7).Capacity);
        Assert.Equal(0, Read(10250, """limit{pool="new"}""", 0).Capacity);
    }

    [Fact]
    public void Policy_change_requires_a_new_hysteresis_observation_even_on_the_same_pod()
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var current = Function(AdmissionMode.Strict);
        var policy = current.Admission!.Shared;
        var old = new PodEvaluator(policy with { Rules = [] });
        var fresh = new PodEvaluator(policy);
        PodSample Read(PodEvaluator evaluator, int depth) => evaluator.Evaluate("worker", "A", 1, 1, clock.Now, 250,
            new Dictionary<string, double> { ["depth"] = depth, ["limit"] = 7 });
        var previous = Read(old, 3);
        Assert.True(state.PublishLocal(previous));
        Assert.Equal(0, state.Limit(current, Pod, false, out _));
        state.UpdatePolicies(new([current], new(1, []), []));
        Assert.False(state.PublishLocal(Read(old, 0)));
        Assert.False(state.Publish(previous with { Sequence = 99 }));
        Assert.True(state.PublishLocal(Read(fresh, 3)));
        Assert.Equal(0, state.Limit(current, Pod, false, out _));
        Assert.True(state.PublishLocal(Read(fresh, 1)));
        Assert.Equal(7, state.Limit(current, Pod, false, out _));
    }

    [Fact]
    public void New_gateway_uid_requires_a_matching_reset_and_rejects_delayed_old_frames()
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var old = Pod with { Name = "C", Uid = "uid1" };
        var snapshot = new DeploymentsInformations([Function(AdmissionMode.Local)], new(2, [old]), []);
        state.Retain(snapshot, 1, "leader");
        var idle = new AdmissionReport("C", [], 1, 0, 100, 1, clock.Now, true, GatewayUid: "uid1");
        Assert.Equal(1, state.Exchange(idle, 1).Ack);
        Assert.False(state.Incomplete);
        var next = snapshot with { SlimFaas = new(2, [old with { Uid = "uid2" }]) };
        state.Retain(next, 1, "leader");
        Assert.True(state.Incomplete);
        Assert.Equal(0, state.Exchange(idle with { Sequence = 2 }, 1).Ack);
        var current = idle with { GatewayUid = "uid2", Incarnation = 50, Demand = new() { ["worker"] = new(0, 1) } };
        Assert.Equal(0, state.Exchange(current with { Reset = false }, 1).Ack);
        Assert.True(state.Incomplete);
        Assert.Equal(1, state.Exchange(current, 1).Ack);
        Assert.False(state.Incomplete);
        Assert.Equal(0, state.Exchange(idle with { Sequence = 3 }, 1).Ack);
        var draining = next with { SlimFaas = new(2, [old with { Uid = "uid2", IsTerminating = true }]) };
        Assert.True(state.CapturePeers(draining).Incomplete);
        state.Retain(draining, 1, "leader");
        Assert.True(state.Incomplete);
        Assert.Equal(1, state.Demand("worker").Executing);
        clock.Now += AdmissionState.LifetimeMs;
        Assert.True(state.Incomplete);
        state.Retain(next with { SlimFaas = new(1, []) }, 1, "leader");
        Assert.False(state.Incomplete);
        Assert.Equal(0, state.Demand("worker").Executing);
    }

    [Fact]
    public void Scaling_view_keeps_the_same_incomplete_peer_versions_across_the_last_page()
    {
        var state = new AdmissionState();
        var f = Function(AdmissionMode.Local) with { Replicas = 2 };
        state.Retain(new([f], new(2, [Pod with { Name = "gateway", Uid = null }]), []), 1, "leader");
        var page = new AdmissionReport("gateway", Enumerable.Range(0, AdmissionReport.Limit)
            .ToDictionary(i => $"other-{i}", _ => new HttpDemand(0, 1)), 1, 0, 1, 1, state.Now, true, true);
        state.Exchange(page, 1);
        var view = state.CapturePeers();
        state.Exchange(page with { Sequence = 2, Reset = false, More = false,
            Demand = new() { ["worker"] = new(0, 1) } }, 1);
        Assert.False(state.Incomplete);
        Assert.Equal(1, state.Demand("worker").Executing);
        Assert.Equal(0, state.Demand("worker", view).Executing);
        Assert.True(view.Incomplete);
        var context = new ScalingFunctionContext(f, DateTime.UtcNow, 0, null,
            0, 2, false, true, null, IncompleteHttpView: view.Incomplete);
        Assert.Equal(2, ScalingDecisionCalculator.Calculate(context, null, null).Target);
    }

    [Fact]
    public void Ten_requests_do_not_put_a_hundred_ten_slot_pods_under_pressure()
    {
        var demand = new HttpDemand(0, 10);
        var times = new AdmissionIntervals();
        for (int i = 0; i < 100; i++)
        {
            var sample = new PodSample("worker", $"pod-{i}", 1, 1, 1, 1000, 10, true, false);
            Assert.Equal(times.Active, MetricsScrapingWorker.Interval(times, demand, sample, i < 10 ? 1 : 0));
            Assert.Equal(i == 0 ? times.Pressure : times.Active,
                MetricsScrapingWorker.Interval(times, demand, sample, i == 0 ? 10 : 0));
        }
    }

    [Fact]
    public void Intervals_track_pressure_activity_and_recovery()
    {
        var times = new AdmissionIntervals();
        Assert.Equal(5000, MetricsScrapingWorker.Interval(times, new(0, 0), null));
        Assert.Equal(1000, MetricsScrapingWorker.Interval(times, new(0, 1), null));
        Assert.Equal(250, MetricsScrapingWorker.Interval(times, new(1, 0), null));
        Assert.Equal(250, MetricsScrapingWorker.Interval(times, new(0, 0),
            new("worker", "A", 1, 1, 1000, 250, 7, true, true)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void Global_demand_divides_by_capacity_once(int replicas)
    {
        var result = MetricsScalingCalculator.DescribeTrigger(ReplicasService.HttpTrigger(10),
            new(ScalerState.Valid, 20, true), 0, replicas);
        Assert.Equal(2, result.RawTarget);
    }

    [Fact]
    public void An_election_keeps_an_unknown_rule_closed_until_resume()
    {
        var policy = new SharedAdmission { Rules = [new("max(depth)", 5, 1)] };
        static bool? Read(PodEvaluator evaluator, int term, int depth) =>
            evaluator.Evaluate("worker", "A", term, 0, 10000, 250, new Dictionary<string, double>
            {
                ["depth"] = depth
            }).Eligible;
        Assert.False(Read(new(policy), 1, 5));
        var promoted = new PodEvaluator(policy);
        Assert.False(Read(promoted, 2, 3));
        Assert.True(Read(promoted, 2, 1));
    }

    [Fact]
    public void Publication_cursor_follows_completion_order_even_if_evaluation_started_earlier()
    {
        var state = new AdmissionState();
        var slow = new PodSample("worker", "A", 1, 0, state.Now, 250, 7, true, false);
        var report = new AdmissionReport("gateway", new(), 1, 0, 1, 1, state.Now, true);
        state.PublishLocal(slow with { Incarnation = "B" });
        var first = state.Exchange(report, 1);
        Assert.Equal("B", Assert.Single(first.Samples).Incarnation);
        state.PublishLocal(slow);
        var second = state.Exchange(report with { Cursor = first.Cursor, Sequence = 2 }, 1);
        Assert.Equal("A", Assert.Single(second.Samples).Incarnation);
        Assert.True(second.Cursor > first.Cursor);
    }

    [Fact]
    public async Task Default_routing_tracks_an_active_stream_for_async_metric_scaling()
    {
        var f = Function(AdmissionMode.Default, true) with { Replicas = 2 };
        var replicas = new Mock<IReplicasService>();
        replicas.SetupGet(r => r.Deployments).Returns(new DeploymentsInformations([f], new(1, []), []));
        var state = new AdmissionState();
        var service = new HttpAdmission(state, replicas.Object, null!, null!, null!, null!, NullLogger<HttpAdmission>.Instance);
        var lease = await service.EnterAsync(f, CancellationToken.None);
        Assert.Null(lease.BaseUrl);
        int Target()
        {
            var demand = state.Demand("worker");
            var context = new ScalingFunctionContext(f, DateTime.UtcNow, 0, null, 0, 1, false, true, null,
                HttpDemand: demand.Total, ActiveHttp: demand.Executing);
            return ScalingDecisionCalculator.Calculate(context, null, new(1, 1, 1, 1, 1, false, [])).Target;
        }
        Assert.Equal(2, Target());
        await service.FinishAsync("worker", lease, false);
        Assert.Equal(1, Target());
    }

    [Fact]
    public async Task Confirmed_release_retries_the_original_claim_after_queue_saturation()
    {
        var db = new Mock<IDatabaseService>();
        var claim = new HttpAdmissionMutation { Id = "once", Owner = "gateway", Function = "worker", Incarnation = "A" };
        var release = claim with { Action = HttpAdmissionAction.Release };
        db.SetupSequence(d => d.ExecuteHttpAdmissionAsync(release))
            .ThrowsAsync(new BatchQueueFullException("commands"))
            .ReturnsAsync(new SlimDataBatchOperationResult { Applied = true });
        var service = new HttpAdmission(new(), null!, db.Object, null!, null!, null!, NullLogger<HttpAdmission>.Instance);
        await service.FinishAsync("worker", new(null, "A", claim), false);
        db.Verify(d => d.ExecuteHttpAdmissionAsync(release), Times.Exactly(2));
    }

    [Fact]
    public void Follower_reports_deltas_zeroes_and_full_recovery_after_gaps_or_election()
    {
        var clock = new Clock();
        var follower = new AdmissionState(clock);
        var leader = new AdmissionState(clock);
        var history = new HistoryHttpMemoryService();
        var reporter = new AdmissionReporter();
        var peer = Pod with { Name = "gateway", Uid = null };
        var snapshot = new DeploymentsInformations([Function(AdmissionMode.Local)], new(2, [peer]), []);
        leader.Retain(snapshot, 1, "leader");
        Assert.True(leader.Incomplete);
        var load = follower.Load("worker");
        load.StartDefault();
        var full = reporter.Next(follower, history, "gateway", 1);
        reporter.Accept(full, leader.Exchange(full, 1));
        Assert.False(leader.Incomplete);
        Assert.Equal(1, leader.Demand("worker").Executing);
        var unchanged = reporter.Next(follower, history, "gateway", 1);
        Assert.Empty(unchanged.Demand);
        reporter.Accept(unchanged, leader.Exchange(unchanged, 1));
        load.Finish("");
        var zero = reporter.Next(follower, history, "gateway", 1);
        Assert.Equal(0, zero.Demand["worker"].Total);
        reporter.Accept(zero, leader.Exchange(zero, 1));
        Assert.Equal(0, leader.Demand("worker").Total);
        Assert.Equal(0, leader.Exchange(full, 1).Ack);
        Assert.Equal(0, leader.Exchange(zero with { Sequence = 5 }, 1).Ack);
        Assert.True(leader.Incomplete);
        reporter.Reset();
        var repair = reporter.Next(follower, history, "gateway", 1);
        reporter.Accept(repair, leader.Exchange(repair, 1));
        Assert.False(leader.Incomplete);
        clock.Now += 3001;
        Assert.True(leader.Incomplete);
        Assert.Equal(0, leader.Exchange(repair with { Sequence = 6 }, 1).Ack);
        leader.Retain(snapshot, 2, "leader");
        Assert.Equal(0, leader.Exchange(full, 2).Ack);
        var context = new ScalingFunctionContext(Function(AdmissionMode.Local), DateTime.UtcNow, 0, null,
            0, 1, false, true, null, IncompleteHttpView: leader.Incomplete);
        Assert.Equal(1, ScalingDecisionCalculator.Calculate(context, null, null).Target);
    }

    [Fact]
    public void A_new_leader_keeps_its_local_publications_when_follower_sequences_overlap()
    {
        var state = new AdmissionState();
        var sample = new PodSample("worker", "old", 1, 1, state.Now, 5000, 1, true, false);
        Assert.True(state.Publish(sample));
        Assert.True(state.PublishLocal(sample with { Incarnation = "new", Term = 2 }));
        Assert.True(state.PublishLocal(sample with { Term = 2 }));
        var page = state.Exchange(new("peer", [], 2, 0, 1, 1, state.Now, true), 2);
        Assert.Equal(["new", "old"], page.Samples.Select(s => s.Incarnation));
        Assert.Equal(2, page.Cursor);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_high_series_beyond_the_history_default_always_blocks_the_pod(bool highFirst)
    {
        var policy = new SharedAdmission { Rules = [new("max(depth)", 5, 1)] };
        var metrics = new Dictionary<string, double>();
        if (highFirst) metrics["depth{pod=\"busy\"}"] = 9;
        for (int i = 0; i < 10000; i++) metrics[$"depth{{pod=\"{i}\"}}"] = 0;
        if (!highFirst) metrics["depth{pod=\"busy\"}"] = 9;
        var sample = new PodEvaluator(policy).Evaluate("worker", "A", 1, 1, 10000, 250, metrics);
        Assert.False(sample.Eligible);
    }

    [Fact]
    public void Expired_peer_allows_a_lower_clock_reset_and_fences_displaced_sessions()
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var original = new AdmissionReport("gateway", new() { ["function"] = new(0, 3) }, 1, 0, 100, 1, clock.Now, true);
        Assert.Equal(1, state.Exchange(original, 1).Ack);
        var restart = original with { Incarnation = 99, Demand = new() { ["function"] = new(0, 1) } };
        Assert.Equal(0, state.Exchange(restart, 1).Ack);
        clock.Now += 3001;
        Assert.Equal(0, state.Exchange(restart with { ObservedMs = clock.Now, Reset = false }, 1).Ack);
        Assert.Equal(1, state.Exchange(restart with { ObservedMs = clock.Now }, 1).Ack);
        foreach (bool reset in new[] { true, false })
            Assert.Equal(0, state.Exchange(original with { Sequence = 2, Reset = reset, ObservedMs = clock.Now }, 1).Ack);
        Assert.Equal(1, state.Demand("function").Executing);
        Assert.False(state.Incomplete);
    }

    [Fact]
    public void Busy_first_page_cannot_starve_the_last_function_or_its_zero()
    {
        var state = new AdmissionState();
        var leader = new AdmissionState();
        var reporter = new AdmissionReporter();
        var history = new HistoryHttpMemoryService();
        for (int i = 0; i <= AdmissionReport.Limit; i++) state.Load($"f-{i}").StartDefault();
        var first = reporter.Next(state, history, "gateway", 1);
        Assert.True(first.More);
        reporter.Accept(first, leader.Exchange(first, 1));
        string tail = state.Loads.Single(f => !first.Demand.ContainsKey(f.Key)).Key;
        for (int i = 0; i < 4; i++)
        {
            foreach (var name in first.Demand.Keys) history.SetTickLastCall(name, DateTime.UtcNow.Ticks + i);
            var page = reporter.Next(state, history, "gateway", 1);
            reporter.Accept(page, leader.Exchange(page, 1));
            if (i != 0) continue;
            Assert.False(page.More);
            Assert.Equal(1, leader.Demand(tail).Executing);
            state.Load(tail).Finish("");
        }
        Assert.Equal(0, leader.Demand(tail).Total);
    }

    private static Dictionary<string, LinkedListNode<FunctionLoad.Waiter>> AddWaiters(AdmissionState state, int count)
    {
        var waiters = new Dictionary<string, LinkedListNode<FunctionLoad.Waiter>>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string name = $"f-{i}";
            var waiter = state.Load(name).TryWait(1);
            Assert.NotNull(waiter);
            waiters.Add(name, waiter);
        }
        return waiters;
    }

    [Fact]
    public void Final_page_transit_counts_towards_scan_age_until_a_fresh_delta()
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var leader = new AdmissionState(clock);
        leader.Retain(new([Function(AdmissionMode.Local)], new(2, [Pod with { Name = "gateway", Uid = null }]), []), 1, "leader");
        var reporter = new AdmissionReporter();
        var history = new HistoryHttpMemoryService();
        var waiters = AddWaiters(state, 4 * AdmissionReport.Limit);
        string changed = "";
        for (int i = 0; i < 4; i++)
        {
            if (i > 0) clock.Now += 900;
            var page = reporter.Next(state, history, "gateway", 1);
            Assert.Equal(i != 3, page.More);
            if (i == 3) clock.Now += 500;
            var reply = leader.Exchange(page, 1);
            Assert.Equal(page.Sequence, reply.Ack);
            reporter.Accept(page, reply);
            Assert.True(leader.Incomplete);
            if (i != 0) continue;
            changed = page.Demand.Keys.First();
            state.Load(changed).StopWaiting(waiters[changed]);
            state.Load(changed).StartDefault();
        }
        var delta = reporter.Next(state, history, "gateway", 1);
        Assert.False(delta.Reset);
        reporter.Accept(delta, leader.Exchange(delta, 1));
        Assert.False(leader.Incomplete);
        Assert.Equal(1, leader.Demand(changed).Executing);
    }

    [Fact]
    public void Slow_pages_refresh_waiting_to_streaming_and_keep_the_view_incomplete_until_reconciliation()
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var leader = new AdmissionState(clock);
        var snapshot = new DeploymentsInformations([Function(AdmissionMode.Local)], new(2, [Pod with { Name = "gateway", Uid = null }]), []);
        leader.Retain(snapshot, 1, "leader");
        var reporter = new AdmissionReporter();
        var history = new HistoryHttpMemoryService();
        var waiters = AddWaiters(state, 5 * AdmissionReport.Limit + 1);
        var first = reporter.Next(state, history, "gateway", 1);
        reporter.Accept(first, leader.Exchange(first, 1));
        foreach (var (name, load) in state.Loads)
        {
            load.StopWaiting(waiters[name]);
            load.StartDefault();
        }
        for (int i = 0; i < 5; i++)
        {
            clock.Now += 800;
            var page = reporter.Next(state, history, "gateway", 1);
            Assert.True(page.More);
            Assert.All(page.Demand.Values, v => Assert.Equal(new HttpDemand(0, 1), v));
            var response = leader.Exchange(page, 1);
            Assert.Equal(page.Sequence, response.Ack);
            reporter.Accept(page, response);
            Assert.True(leader.Incomplete);
        }
        var final = reporter.Next(state, history, "gateway", 1);
        Assert.False(final.More);
        reporter.Accept(final, leader.Exchange(final, 1));
        Assert.False(leader.Incomplete);
        foreach (var (name, _) in state.Loads) Assert.Equal(1, leader.Demand(name).Executing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Slow_two_way_pagination_finishes_before_periodic_reconciliation(bool demand)
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var leader = new AdmissionState(clock);
        var reporter = new AdmissionReporter();
        var history = new HistoryHttpMemoryService();
        for (int i = 0; i < 1665; i++)
        {
            if (demand) state.Load($"f-{i}").StartDefault();
            leader.PublishLocal(new($"f-{i}", "pod", 1, 0, clock.Now, 30000, 1, true, false));
        }
        int sent = 0;
        var seen = new HashSet<string>();
        for (int i = 0; i < 16; i++)
        {
            var page = reporter.Next(state, history, "node", 1);
            var ack = leader.Exchange(page, 1);
            Assert.Equal(page.Sequence, ack.Ack);
            sent += page.Demand.Count;
            foreach (var sample in ack.Samples) Assert.True(seen.Add(sample.Function));
            reporter.Accept(page, ack);
            if (!page.More && !ack.More) break;
            clock.Now += 800;
            Assert.True(i < 15);
        }
        Assert.Equal(1665, seen.Count);
        Assert.Equal(demand ? 1665 : 0, sent);
    }

    [Fact]
    public void A_slow_peer_receives_bounded_pages_and_old_incarnations_cannot_overwrite_a_restart()
    {
        var state = new AdmissionState();
        var leader = new AdmissionState();
        var reporter = new AdmissionReporter();
        var history = new HistoryHttpMemoryService();
        for (int i = 0; i < 300; i++)
        {
            state.Load($"f-{i}").StartDefault();
            leader.PublishLocal(new($"f-{i}", "pod", 1, 0, state.Now, 5000, 1, true, false));
        }
        int sent = 0, received = 0;
        for (int i = 0; i < 3; i++)
        {
            var page = reporter.Next(state, history, "node", 1);
            var result = leader.Exchange(page, 1);
            Assert.InRange(page.Demand.Count, 1, AdmissionReport.Limit);
            Assert.InRange(result.Samples.Length, 1, AdmissionReport.Limit);
            sent += page.Demand.Count;
            received += result.Samples.Length;
            reporter.Accept(page, result);
        }
        Assert.Equal(300, sent);
        Assert.Equal(300, received);
        var old = reporter.Next(state, history, "node", 1);
        Assert.Equal(1, leader.Exchange(old with { Incarnation = old.Incarnation + 1, Sequence = 1, Reset = true }, 1).Ack);
        Assert.Equal(0, leader.Exchange(old with { Reset = true }, 1).Ack);
    }
}
