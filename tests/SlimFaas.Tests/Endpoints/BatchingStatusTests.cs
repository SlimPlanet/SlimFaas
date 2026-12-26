using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SlimData;
using SlimFaas.Database;
using SlimFaas.Endpoints;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas.Tests.Endpoints;

public class BatchingStatusTests
{
    [Fact]
    public async Task StreamOnlyAttributesLocalMutationGaugesToTheServingNode()
    {
        var tracker = new NetworkActivityTracker();
        var clock = new Clock();
        var metrics = new SlimDataBatchMetrics(clock);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var snapshots = new StatusStreamSnapshotCache(new Nodes(tracker.NodeId),
            new FunctionStatusCache(cache, new WebSocketFunctionRepositoryMock()), tracker,
            new MemorySlimFaasQueue(), new OptionsWrapper<SlimFaasOptions>(new()),
            NullLogger<StatusStreamSnapshotCache>.Instance, batchMetrics: metrics);

        Assert.DoesNotContain("Batching", await snapshots.GetStateFrameAsync(true, CancellationToken.None));
        metrics.Publish(SlimDataBatchSummary.From(SlimDataBatchMode.PartitionedByKey, true,
            new(72.5, SlimDataBatchLoadLevel.High, new(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(3))),
            [new("private-queue-1", 2, 1024), new("private-queue-2", 3, 4096)]));

        var frame = await snapshots.GetStateFrameAsync(true, CancellationToken.None);
        Assert.DoesNotContain("private-queue", frame);
        Assert.DoesNotContain("10.0.0.", frame);
        var payload = JsonSerializer.Deserialize(frame.AsSpan("event: state\ndata: ".Length),
            StatusStreamSerializerContext.Default.StatusStreamPayload);
        Assert.Collection(payload!.SlimFaasNodes!,
            peer =>
            {
                Assert.False(peer.IsLocal);
                Assert.Null(peer.Batching);
            },
            local =>
            {
                Assert.True(local.IsLocal);
                Assert.Equal(tracker.NodeId, local.Name);
                Assert.Equal(new SlimDataBatchSummary("PartitionedByKey", 2, 72.5, true, false, 100, 3, 5, 5120),
                    local.Batching);
            });

        clock.Seconds = 15;
        Assert.DoesNotContain("Batching", await snapshots.GetStateFrameAsync(true, CancellationToken.None));
    }

    [Theory]
    [InlineData(true, 0, 0)]
    [InlineData(false, 225, 3)]
    public void LowLoadOnlyActivatesTheFastPathWhenEnabled(bool enabled, int delay, int coalesce)
    {
        var summary = SlimDataBatchSummary.From(SlimDataBatchMode.Global, enabled,
            new(0, SlimDataBatchLoadLevel.Low, new(TimeSpan.FromMilliseconds(delay), TimeSpan.FromMilliseconds(coalesce))),
            [new AdaptiveBatchQueueStatistics("commands", 0, 0)]);
        Assert.Equal(new SlimDataBatchSummary("Global", 1, 0, enabled, enabled, delay, coalesce, 0, 0), summary);
    }

    private sealed class Clock : TimeProvider
    {
        public int Seconds { get; set; }
        public override long GetTimestamp() => Seconds * TimestampFrequency;
    }

    private sealed class Nodes(string local) : IReplicasService
    {
        public DeploymentsInformations Deployments { get; } = new([], new(2,
            [new(local + "-peer", true, true, "10.0.0.1", "slimfaas"),
             new(local, true, true, "10.0.0.2", "slimfaas")]), []);
        public Task<DeploymentsInformations> SyncDeploymentsAsync(string kubeNamespace) => throw new NotSupportedException();
        public Task CheckScaleAsync(string kubeNamespace) => throw new NotSupportedException();
    }
}
