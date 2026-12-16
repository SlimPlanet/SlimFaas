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
    public void Configuration_is_optional_and_static_limits_do_not_enable_scrapes()
    {
        var annotations = new Dictionary<string, string>();
        Assert.Null(FunctionMetadataParser.Parse(annotations, "worker").Admission);
        annotations["SlimFaas/Admission"] = """{"Sync":{"Mode":"StrictBatched"}}""";
        var config = FunctionMetadataParser.Parse(annotations, "worker").Admission!;
        Assert.True(config.Strict);
        Assert.False(config.Collect);
        Assert.Equal(128, config.Sync.MaxPendingPerGateway);
        Assert.Null(config.Sync.MaxWaitSeconds);
        Assert.Equal(250, config.Shared.ScrapeMs.Pressure);
    }

    [Theory]
    [InlineData("""{"Sync":{"Mode":"MetricsStrict"}}""")]
    [InlineData("""{"Sync":{"MaxWaitSeconds":0}}""")]
    [InlineData("""{"Shared":{"Rules":[{"Query":"max(x)","StopAt":1,"ResumeAt":2}]}}""")]
    [InlineData("""{"Shared":{"MaxConcurrencyQuery":"max("}}""")]
    [InlineData("""{"Shared":{"ScrapeMs":{"Pressure":0}}}""")]
    [InlineData("""{"Async":{"UseMetric":true}}""")]
    [InlineData("null")]
    public void Rejects_invalid_policy(string json) =>
        Assert.Throws<FormatException>(() => FunctionMetadataParser.Parse(
            new Dictionary<string, string> { ["SlimFaas/Admission"] = json }, "worker"));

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
        Assert.Null(Read(0, 0, 1.5).Capacity);
        Assert.Null(Read(0, 0, -1).Capacity);
        var partial = evaluator.Evaluate("worker", "A", 1, 2, 10100, 250, new Dictionary<string, double> { ["load"] = 0 });
        Assert.Null(partial.Eligible);
        Assert.Null(partial.Capacity);
    }

    [Theory]
    [InlineData(AdmissionMode.Strict, false, 7)]
    [InlineData(AdmissionMode.StrictBatched, false, 7)]
    [InlineData(AdmissionMode.Strict, true, 0)]
    [InlineData(AdmissionMode.StrictBatched, true, 0)]
    [InlineData(AdmissionMode.Local, false, 10)]
    [InlineData(AdmissionMode.Default, true, 0)]
    public void Per_path_eligibility_and_sample_lifetime(AdmissionMode mode, bool useMetrics, int expected)
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var f = Function(mode, useMetrics);
        var sample = new PodSample("worker", "A", 2, 9, clock.Now, 250, 7, false, true);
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
    public void Single_pod_counters_are_atomic_and_queues_are_not_summed_across_peers()
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var f = Function(AdmissionMode.Local);
        var sample = new PodSample("worker", "A", 1, 1, clock.Now, 250, 7, true, false);
        state.Publish(sample);
        var load = state.Load("worker");
        Parallel.For(0, 50, _ => load.TryStart(f, state));
        Assert.Equal(7, load.Snapshot().Executing);
        Assert.True(load.TryWait(1));
        Assert.False(load.TryWait(1));
        load.StopWaiting();
        load.Finish("A");
        state.UpdateQueue("worker", new(3, 1, 100, []));
        var peer = new AdmissionReport("gateway-2", new() { ["worker"] = new(1, 2) }, 1, 0);
        state.Exchange(peer, 1);
        Assert.Empty(state.Exchange(peer with { Cursor = 1 }, 1).Samples);
        Assert.Equal(new HttpDemand(4, 9), state.Demand("worker"));
        clock.Now += 3001;
        Assert.Equal(new HttpDemand(3, 7), state.Demand("worker"));
    }

    [Fact]
    public void A_pending_claim_moves_to_execution_without_duplicating_demand()
    {
        var state = new AdmissionState();
        var load = state.Load("worker");
        var f = Function(AdmissionMode.Local);
        state.Publish(new("worker", "A", 1, 1, state.Now, 5000, 7, true, false));
        Assert.True(load.TryWait(1));
        Assert.NotNull(load.TryStart(f, state, waiting: true));
        Assert.Equal(new HttpDemand(1, 0), load.Snapshot());
        load.Confirm();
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
    public void Intervals_track_pressure_activity_and_recovery()
    {
        var times = new AdmissionIntervals();
        Assert.Equal(5000, MetricsScrapingWorker.Interval(times, new(0, 0), null));
        Assert.Equal(1000, MetricsScrapingWorker.Interval(times, new(0, 1), null));
        Assert.Equal(250, MetricsScrapingWorker.Interval(times, new(1, 0), null));
        Assert.Equal(250, MetricsScrapingWorker.Interval(times, new(0, 0),
            new("worker", "A", 1, 1, 1000, 250, 7, true, true)));
    }
}
