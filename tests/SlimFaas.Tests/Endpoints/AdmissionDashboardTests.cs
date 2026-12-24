using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SlimData;
using SlimData.Commands;
using SlimFaas.Endpoints;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using SlimFaas.Workers;

namespace SlimFaas.Tests.Endpoints;

public sealed class AdmissionDashboardTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Now = 10000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Now);
    }

    private sealed class Inventory(DeploymentInformation function) : IReplicasService
    {
        public DeploymentsInformations Deployments { get; } = new([function], new(1, []), []);
        public Task<DeploymentsInformations> SyncDeploymentsAsync(string kubeNamespace) => throw new NotSupportedException();
        public Task CheckScaleAsync(string kubeNamespace) => throw new NotSupportedException();
    }

    private static readonly PodInformation Pod = new("worker-a", true, true, "10.0.0.1", "worker", [80])
    {
        Uid = "internal-id", Annotations = new Dictionary<string, string>
        {
            ["prometheus.io/scrape"] = "true", ["prometheus.io/port"] = "9090",
            ["prometheus.io/path"] = "/private-metrics"
        }
    };

    private static DeploymentInformation Function(AdmissionMode mode = AdmissionMode.Local) =>
        new("worker", "local", [Pod], new(), 1, EndpointReady: true, Admission: new() { Sync = new(mode) });

    private static FunctionStatusDetailed Project(DeploymentInformation function, AdmissionState state) =>
        Assert.Single(AdmissionDashboard.ForBrowser([FunctionEndpointsHelpers.MapToFunctionStatusDetailed(function)],
            new Inventory(function).Deployments, state));

    [Fact]
    public async Task Stream_reports_hysteresis_staleness_and_recovery_without_revealing_the_scrape_target()
    {
        var clock = new Clock();
        var state = new AdmissionState(clock) { ReadTerm = () => 1 };
        var policy = new SharedAdmission { MaxConcurrencyQuery = "max(limit)", Rules = [new("max(secret_depth)", 5, 1)] };
        var function = Function() with { Admission = new() { Sync = new(AdmissionMode.Local), Shared = policy } };
        var evaluator = new PodEvaluator(policy);
        void Publish(int depth)
        {
            var sample = evaluator.Evaluate("worker", Pod.Uid!, 1, 0, clock.Now, 250,
                new Dictionary<string, double> { ["limit"] = 20, ["secret_depth"] = depth }) with
            { Reason = ScrapeReason.Waiting, MetricsUrl = Pod.MetricsTarget() };
            // Carry hints through the actual peer serializer.
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new AdmissionSnapshot(1, 0, [sample], 0),
                AdmissionJson.Default.AdmissionSnapshot);
            Assert.True(state.PublishLocal(JsonSerializer.Deserialize(bytes, AdmissionJson.Default.AdmissionSnapshot)!.Samples[0]));
        }

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var statuses = new FunctionStatusCache(cache, new WebSocketFunctionRepositoryMock());
        var inventory = new Inventory(function);
        using var stream = new StatusStreamSnapshotCache(inventory, statuses, new NetworkActivityTracker(),
            new MemorySlimFaasQueue(), new OptionsWrapper<SlimFaasOptions>(new()),
            NullLogger<StatusStreamSnapshotCache>.Instance, admission: state);
        async Task<PodAdmissionStatus> ReadAsync()
        {
            string frame = await stream.GetStateFrameAsync(true, CancellationToken.None);
            Assert.DoesNotContain(Pod.Ip, frame);
            Assert.DoesNotContain(Pod.Uid!, frame);
            Assert.DoesNotContain("private-metrics", frame);
            Assert.DoesNotContain("secret_depth", frame);
            var payload = JsonSerializer.Deserialize(frame.AsSpan("event: state\ndata: ".Length),
                StatusStreamSerializerContext.Default.StatusStreamPayload)!;
            return Assert.Single(Assert.Single(payload.Functions).Pods).Admission!;
        }

        Assert.Equal("Missing", (await ReadAsync()).State);
        Publish(0);
        var load = state.Load("worker");
        Assert.Same(Pod, load.TryStart(function, state));
        Publish(5);
        clock.Now += 20;
        var paused = await ReadAsync();
        Assert.Equal(new PodAdmissionStatus("Paused", 1, 20, 10, 10, 0, 0,
            new("Pressure", "Waiting", 250, 20), new(1, 5, 5, 1)), paused);
        Assert.Null(load.TryStart(function, state));
        Publish(3);
        Assert.Equal(new BlockingRuleStatus(1, 3, 5, 1), (await ReadAsync()).Rule);
        clock.Now += 500;
        var stale = await ReadAsync();
        Assert.Equal("Stale", stale.State);
        Assert.Null(stale.Limit);
        Assert.Equal(0, stale.Usable);
        Assert.Null(load.TryStart(function, state));
        Publish(1);
        var available = await ReadAsync();
        Assert.Equal("Available", available.State);
        Assert.Null(available.Rule);
        Assert.Equal(9, available.Usable);
        Assert.Same(Pod, load.TryStart(function, state));
        Assert.Null(statuses.GetAllDetailed(inventory)[0].Pods[0].Admission);
    }

    [Fact]
    public void Local_status_distinguishes_waiting_dispatches_and_active_slots()
    {
        var clock = new Clock();
        var state = new AdmissionState(clock);
        var function = Function() with { NumberParallelRequestPerPod = 8 };
        var load = state.Load("worker");
        var window = load.DispatchesFor(Pod.Uid!, clock);
        for (int i = 0; i < 7; i++)
        {
            Assert.Same(Pod, load.TryStart(function, state));
            window.Record();
        }
        Assert.Equal(new PodAdmissionStatus("NearCapacity", 7, null, 8, 8, 1, 7, null, null),
            Project(function, state).Pods[0].Admission);
        Assert.Same(Pod, load.TryStart(function, state));
        window.Record();
        window.Undo(window.Record());
        Assert.Null(load.TryStart(function, state));
        Assert.NotNull(load.TryWait(1));
        var full = Project(function, state);
        Assert.Equal("Full", full.Pods[0].Admission!.State);
        Assert.Equal(new FunctionAdmissionStatus("Local", 1, 0, 8, 30), full.Admission);
        load.Finish(Pod.Uid!);
        Assert.Equal(8, Project(function, state).Pods[0].Admission!.Dispatches);
        clock.Now += 30000;
        Assert.Equal(new FunctionAdmissionStatus("Local", 1, 1, 0, 30), Project(function, state).Admission);
        window.Record();
        load.RetainDispatches([Pod with { Uid = "replacement" }]);
        Assert.Equal(0, load.RecentDispatches(Pod.Uid!, clock.Now));
    }

    [Fact]
    public void Strict_status_includes_other_gateways_committed_claims_once_and_observes_term_changes()
    {
        var clock = new Clock();
        var data = new SlimDataState(
            ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
            ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
            ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
        var state = new AdmissionState(clock) { ReadQueues = data.CapturePayload, ReadTerm = () => 1 };
        var function = Function(AdmissionMode.Strict);
        var pending = Project(function, state);
        Assert.Null(pending.Admission!.Remaining);
        Assert.Equal("WaitingForBudget", pending.Pods[0].Admission!.State);

        void Apply(HttpAdmissionMutation mutation)
        {
            var result = new SlimDataBatchOperationResult();
            HttpAdmissionStore.Apply(mutation, data, clock.GetUtcNow().Ticks, result);
            Assert.True(result.Applied);
        }
        var config = new HttpAdmissionMutation
        {
            Function = "worker", Term = 1, Revision = 1, Maximum = 2,
            Pods = [new(Pod.Ip, Pod.Uid!, 4, true, true)]
        };
        Apply(config);
        var claim = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.Acquire, Function = "worker", Term = 1, Revision = 1,
            Owner = "peer", Id = "peer-1", Incarnation = Pod.Uid!
        };
        Apply(claim);
        var active = Project(function, state);
        Assert.Equal(new FunctionAdmissionStatus("Strict", 0, 1, 0, 30), active.Admission);
        Assert.Equal(new PodAdmissionStatus("Available", 1, null, 10, 4, 1, 0, null, null), active.Pods[0].Admission);
        Apply(claim with { Id = "peer-2" });
        Assert.Equal("FunctionFull", Project(function, state).Pods[0].Admission!.State);
        state.HasConsensus = () => false;
        Assert.Equal("WaitingForBudget", Project(function, state).Pods[0].Admission!.State);
        state.HasConsensus = () => true;
        state.ReadTerm = () => 2;
        Assert.Null(Project(function, state).Pods[0].Admission!.InFlight);
    }

    [Fact]
    public void Readiness_and_rollouts_never_attribute_a_replaced_or_unroutable_pod()
    {
        var state = new AdmissionState();
        var function = Function();
        var draining = function with { Pods = [Pod with { IsTerminating = true }] };
        Assert.Equal("Draining", Project(draining, state).Pods[0].Admission!.State);
        var starting = function with { Pods = [Pod with { Ready = false }] };
        Assert.Equal("NotReady", Project(starting, state).Pods[0].Admission!.State);
        Assert.Null(Project(Function(AdmissionMode.Default), state).Admission);
        var replacement = function with { Pods = [Pod with { Uid = "replacement" }] };
        var previous = FunctionEndpointsHelpers.MapToFunctionStatusDetailed(function);
        Assert.Null(AdmissionDashboard.ForBrowser([previous], new Inventory(replacement).Deployments, state)[0].Admission);
    }

    [Fact]
    public void Scrape_reason_does_not_depend_on_the_numeric_interval()
    {
        var intervals = new AdmissionIntervals(250, 250, 250);
        var sample = new PodSample("worker", "one", 1, 0, 1000, 250, 2, true, false);
        ScrapeReason Reason(int waiting, int active, int local, bool pressure = false)
        {
            Assert.Equal(250, MetricsScrapingWorker.Interval(intervals, new(waiting, active),
                sample with { Pressure = pressure }, local, out var reason));
            return reason;
        }
        Assert.Equal(ScrapeReason.Idle, Reason(0, 0, 0));
        Assert.Equal(ScrapeReason.Executing, Reason(0, 1, 0));
        Assert.Equal(ScrapeReason.Waiting, Reason(1, 0, 0));
        Assert.Equal(ScrapeReason.Metrics, Reason(0, 0, 0, true));
        Assert.Equal(ScrapeReason.Busy, Reason(0, 2, 2));
    }
}
