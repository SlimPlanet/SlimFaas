using System.Text.Json;
using DotNext.Net.Cluster.Consensus.Raft;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SlimFaas.Endpoints;
using SlimFaas.Kubernetes;
using SlimFaas.Tests.Scaling;

namespace SlimFaas.Tests.Endpoints;

public sealed class ScalingLiveStreamTests
{
    [Fact]
    public async Task Decisions_may_precede_or_follow_the_inventory_but_mismatched_counts_never_leak_into_the_card()
    {
        var fixture = new ScalingTestFixture();
        await fixture.SetFunctions();
        fixture.Scrape(73);
        await fixture.Replicas.CheckScaleAsync("default");
        var summary = fixture.Diagnostics.GetSummaries()[fixture.Name];
        Assert.Equal("ScaleUp", summary.Action);
        var master = new Mock<IMasterService>();
        master.SetupGet(m => m.IsMaster).Returns(true);
        var leader = new StatusLeader(Mock.Of<IRaftCluster>(), fixture.Options, Mock.Of<INamespaceProvider>(),
            master.Object, fixture.Diagnostics);
        var replicas = new Mock<IReplicasService>();
        var inventory = fixture.Replicas.Deployments;
        var worker = Assert.Single(inventory.Functions);
        async Task<FunctionStatusDetailed> Snapshot(int requested, PodType type = PodType.Deployment)
        {
            replicas.SetupGet(r => r.Deployments).Returns(inventory with
            {
                Functions = [worker with { Replicas = requested, PodType = type }]
            });
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var statuses = new FunctionStatusCache(cache, new WebSocketFunctionRepositoryMock());
            using var stream = new StatusStreamSnapshotCache(replicas.Object, statuses, fixture.Tracker,
                new MemorySlimFaasQueue(), fixture.Options, NullLogger<StatusStreamSnapshotCache>.Instance, leader: leader);
            string frame = await stream.GetStateFrameAsync(true, CancellationToken.None);
            Assert.Null(Assert.Single(statuses.GetAllDetailed(replicas.Object)).Scaling);
            var payload = JsonSerializer.Deserialize(frame.AsSpan("event: state\ndata: ".Length),
                StatusStreamSerializerContext.Default.StatusStreamPayload)!;
            return Assert.Single(payload.Functions);
        }

        Assert.Equal(summary, (await Snapshot(summary.Current)).Scaling);
        Assert.Equal(summary, (await Snapshot(summary.Target, PodType.StatefulSet)).Scaling);
        Assert.Null((await Snapshot(summary.Target + 1)).Scaling);
        Assert.Null((await Snapshot(summary.Current, PodType.WebSocket)).Scaling);
        master.SetupGet(m => m.IsMaster).Returns(false);
        Assert.Null((await Snapshot(summary.Current)).Scaling);
    }
}
