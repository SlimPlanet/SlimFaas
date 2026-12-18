using System.Collections.Immutable;
using SlimData;
using SlimData.Commands;
using SlimFaas.Kubernetes;

namespace SlimFaas.Tests.Scaling;

public sealed class StreamScalingTests
{
    private readonly ScalingTestFixture _fixture = new();
    private readonly SlimDataState _state = new(
        ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
        ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
        ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);

    [Theory]
    [InlineData(2, 1, 2)]
    [InlineData(5, 2, 3)]
    public async Task Stream_target_depends_on_work_and_per_pod_capacity_only(int orders, int perPod, int expected)
    {
        await _fixture.SetFunctions(functions: [new(_fixture.Name, "default", [], new(), 4,
            Scale: _fixture.Config, NumberParallelRequestPerPod: perPod)]);
        _fixture.Scrape(0);
        SeedOrders(orders);

        var preview = await _fixture.Simulation.SimulateAsync(new(_fixture.Name, CurrentReplicas: 1), default);
        Assert.Equal(expected, preview.Current.RawTarget);
        Assert.Equal("AverageValue", Assert.Single(preview.Current.Triggers, t => t.Metric == "stream_work").MetricType);
        Assert.Equal(expected, preview.Simulated.RawTarget);
        await _fixture.Replicas.CheckScaleAsync("default");
        Assert.Equal(expected, _fixture.State().Decision!.RawTarget);
    }

    [Fact]
    public async Task Native_stream_work_wakes_scales_and_drains_without_exporter_or_observer_side_effects()
    {
        _fixture.Config = new() { ReplicaMax = 5, Triggers = [] };
        await _fixture.SetFunctions();
        SeedOrders(80);
        long ticks = _fixture.Http.GetTicksLastCall(_fixture.Name);
        var preview = await _fixture.Simulation.SimulateAsync(new(_fixture.Name), default);
        Assert.Equal(0, _fixture.Replicas.Deployments.Functions[0].Replicas);
        Assert.Equal(ticks, _fixture.Http.GetTicksLastCall(_fixture.Name));
        Assert.Contains(preview.Current.Reasons, reason => reason.Code == "StreamDemand");
        await _fixture.Replicas.CheckScaleAsync("default");
        Assert.Equal(4, _fixture.Replicas.Deployments.Functions[0].Replicas);
        // The native trigger must consume the default 15-second scale-up budget on its own.
        await _fixture.Replicas.CheckScaleAsync("default");
        Assert.Equal(4, _fixture.Replicas.Deployments.Functions[0].Replicas);
        _fixture.Time.Now = _fixture.Time.Now.AddSeconds(16);
        await _fixture.Replicas.CheckScaleAsync("default");
        Assert.Equal(5, _fixture.Replicas.Deployments.Functions[0].Replicas);
        for (int i = 0; i < 80; i++)
        {
            var attempt = Apply(DurableStreamAction.Reserve).Delivery!;
            Apply(DurableStreamAction.Complete, attempt.ElementId, i == 0 ? 400 : 200);
        }
        Assert.Equal(0, _fixture.StreamDemand.Capture()[_fixture.Name]);
        Apply(DurableStreamAction.Append);
        var deferred = Apply(DurableStreamAction.Reserve).Delivery!;
        Apply(DurableStreamAction.Complete, deferred.ElementId, 202);
        Apply(DurableStreamAction.Unsubscribe);
        Assert.Equal(1, _fixture.StreamDemand.Capture()[_fixture.Name]);
        Apply(DurableStreamAction.Complete, deferred.ElementId);
        Assert.False(_fixture.StreamDemand.Capture().ContainsKey(_fixture.Name));
        _fixture.Time.Now = _fixture.Time.Now.AddHours(1);
        for (int i = 0; i < 3; i++)
        {
            await _fixture.Replicas.CheckScaleAsync("default");
            _fixture.Time.Now = _fixture.Time.Now.AddMinutes(10);
        }
        Assert.Equal(0, _fixture.Replicas.Deployments.Functions[0].Replicas);
    }

    private void SeedOrders(int count)
    {
        _fixture.StreamDemand.SetReader(_state.CapturePayload);
        Apply(DurableStreamAction.Configure);
        Apply(DurableStreamAction.Subscribe);
        for (int i = 0; i < count; i++) Apply(DurableStreamAction.Append);
    }

    private DurableStreamMutationResult Apply(DurableStreamAction action, string element = "", int code = 200) =>
        DurableStreamStore.Apply(new()
        {
            Action = action, Stream = "orders", Function = _fixture.Name, NewId = Guid.NewGuid().ToString("N"),
            NowTicks = _fixture.Time.Now.UtcDateTime.Ticks, ElementId = element, StatusCode = code,
            Owner = "node", Replica = "replica", MaximumParallel = 100, MaximumPerReplica = 100
        }, _state);
}
