using System.Collections.Immutable;
using SlimData;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using SlimFaas.Scaling;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SlimData.Commands;
using SlimFaas.Database;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas.Tests.Scaling;

public sealed class ActivityScalingTests
{
    [Fact]
    public async Task Starting_a_call_during_dispatch_revokes_the_next_reduction()
    {
        var fixture = new ScalingTestFixture();
        await fixture.SetFunctions(functions: [
            new("first", "default", [], new(), 1),
            new("second", "default", [], new(), 1)
        ]);
        fixture.Http.ConfirmView(["first", "second"], default, default);
        fixture.Kubernetes.Setup(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "first")))
            .Callback(() => fixture.Http.BeginActiveCall("second")).ReturnsAsync((ReplicaRequest request) => request);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "first")), Times.Once);
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "second")), Times.Never);
    }

    [Fact]
    public async Task Invalidating_after_wake_revokes_the_remaining_reductions()
    {
        var fixture = new ScalingTestFixture();
        await fixture.SetFunctions(functions: [
            new("wake", "default", [], new(), 0),
            new("idle", "default", [], new(), 1)
        ]);
        fixture.Http.ConfirmView(["wake", "idle"], default, default);
        fixture.Http.SetTickLastCall("wake", fixture.Time.Now.Ticks);
        fixture.Kubernetes.Setup(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "wake")))
            .Callback(fixture.Http.InvalidateView).ReturnsAsync((ReplicaRequest request) => request);

        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas == 1)), Times.Once);
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas == 0)), Times.Never);
        fixture.Http.ConfirmView(["wake", "idle"], default, default);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas == 0)), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_activity_input_blocks_only_affected_reductions(bool global)
    {
        var fixture = new ScalingTestFixture();
        fixture.Http.ConfirmView(["cache", "unrelated"], default, default);
        await fixture.SetFunctions(functions: [
            new("cache", "default", [], new(), 1, ReplicasStartAsSoonAsOneFunctionRetrieveARequest: global),
            new("api", "default", [], new(), 0, DependsOn: global ? null : ["cache"]),
            new("unrelated", "default", [], new(), 1)
        ]);

        var preview = await fixture.Simulation.SimulateAsync(new("cache"), default);
        Assert.Equal(1, preview.Current.Target);
        Assert.Equal(1, preview.Simulated.Target);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "cache")), Times.Never);
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "unrelated" && r.Replicas == 0)), Times.Once);

        fixture.Http.SetTickLastCall("api", fixture.Time.Now.Ticks);
        fixture.Http.ConfirmView(["cache", "api", "unrelated"], default, default);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "cache")), Times.Never);
        fixture.Time.Now = fixture.Time.Now.AddMinutes(6);
        fixture.Http.ConfirmView(["cache", "api", "unrelated"], default, default);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "cache" && r.Replicas == 0)), Times.Once);
    }

    [Fact]
    public async Task A_local_stream_vetoes_reduction_even_with_a_current_view_and_expired_ticks()
    {
        var fixture = new ScalingTestFixture();
        await fixture.SetFunctions(functions: [new("stream", "default", [], new(), 1, TimeoutSecondBeforeSetReplicasMin: 1)]);
        fixture.Http.BeginActiveCall("stream");
        fixture.Time.Now = DateTimeOffset.UtcNow.AddSeconds(2);
        fixture.Http.ConfirmView(["stream"], default, default);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.IsAny<ReplicaRequest>()), Times.Never);
        fixture.Http.EndActiveCall("stream");
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas == 0)), Times.Once);
    }

    [Fact]
    public async Task Slow_checkpoint_expires_the_last_pass_but_does_not_block_wake()
    {
        var fixture = new ScalingTestFixture();
        fixture.Time.Now = DateTimeOffset.UtcNow;
        await fixture.SetFunctions(functions: [
            new("stream", "default", [], new(), 1, TimeoutSecondBeforeSetReplicasMin: 5),
            new("idle", "default", [], new(), 1),
            new("wake", "default", [], new(), 0)
        ]);
        var db = new Mock<IDatabaseService>();
        db.Setup(d => d.GetAsync(It.IsAny<string>())).ReturnsAsync((byte[]?)null);
        var pending = new TaskCompletionSource<KeyValueCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        db.Setup(d => d.SetAsync("TicksLastCall:stream", It.IsAny<byte[]?>(), 2592000000,
            KeyValueOperation.Set, 0, 0)).Returns(pending.Task);
        using var worker = new HistorySynchronizationWorker(fixture.Replicas, fixture.Http, new(db.Object),
            NullLogger<HistorySynchronizationWorker>.Instance, Mock.Of<ISlimDataStatus>(), Microsoft.Extensions.Options.Options.Create(new WorkersOptions()));
        await worker.SynchronizeAsync(default);
        fixture.Http.BeginActiveCall("stream");
        var pass = worker.SynchronizeAsync(default);
        Assert.False(pass.IsCompleted);
        fixture.Time.Now = fixture.Time.Now.AddSeconds(8);
        fixture.Http.SetTickLastCall("wake", fixture.Time.Now.Ticks);
        await fixture.Replicas.CheckScaleAsync("default");
        pending.SetResult(new());
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "wake" && r.Replicas == 1)), Times.Once);
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas == 0)), Times.Never);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas == 0)), Times.Never);

        fixture.Http.EndActiveCall("stream");
        await worker.SynchronizeAsync(default);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas == 0)), Times.Exactly(2));
    }

    [Fact]
    public void Renewal_with_unchanged_names_refreshes_the_deadline()
    {
        var clock = new ScalingTestFixture.Clock();
        var history = new HistoryHttpMemoryService(clock);
        history.ConfirmView(["api"], default, default);
        clock.Now = clock.Now.AddSeconds(2);
        history.ConfirmView(["api"], default, default);
        clock.Now = clock.Now.AddSeconds(2);
        Assert.True(history.View!.Covers("api"));
        clock.Now = clock.Now.AddSeconds(1);
        Assert.False(history.View!.Covers("api"));
    }

    [Fact]
    public void A_peer_reports_calls_until_their_end_is_checkpointed()
    {
        var history = new HistoryHttpMemoryService();
        history.BeginActiveCall("api");
        long started = history.GetTicksLastCall("api");
        var state = new SlimDataPayload { KeyValues = ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty
            .Add("TicksLastCall:api", MemoryPack.MemoryPackSerializer.Serialize(started)) };
        history.ReadApplied = () => state;
        Assert.Equal(["api"], history.PendingCalls());
        history.EndActiveCall("api");
        history.SetTickLastCall("api", started + 1);
        Assert.Equal(["api"], history.PendingCalls());
        state.KeyValues = state.KeyValues.Add("TicksLastCall:other", MemoryPack.MemoryPackSerializer.Serialize(started + 2));
        Assert.Equal(["api"], history.PendingCalls());
        state.KeyValues = state.KeyValues.SetItem("TicksLastCall:api", MemoryPack.MemoryPackSerializer.Serialize(started + 1));
        Assert.Empty(history.PendingCalls());
    }

    [Fact]
    public async Task Gateway_activity_uses_the_advertised_protocol_and_respects_the_private_port()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(System.Net.IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
            server.Listen(System.Net.IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });
        await using var app = builder.Build();
        var protocols = new System.Collections.Concurrent.ConcurrentQueue<string>();
        app.MapGet("/internal/scaling/activity", (HttpContext context) =>
        {
            protocols.Enqueue(context.Request.Protocol);
            return "[]";
        });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(limit.Token);
        var ports = app.Urls.Select(url => new Uri(url).Port).ToArray();
        var peer = new PodInformation("peer", true, true, "127.0.0.1", "slimfaas", [3262, .. ports]);
        var inventory = new DeploymentsInformations([], new(1, [peer]), []);
        var options = new SlimFaasOptions { H2cPorts = [ports[0]], BaseSlimDataUrl = "http://{pod_ip}:3262" };
        using var handler = ScalingLeaderClient.CreateHandler();
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(ScalingLeaderClient.HttpClientName)).Returns(() => new HttpClient(handler, false));
        foreach (int? port in new int?[] { null, ports[1], ports[0] })
        {
            options.PrivatePort = port;
            Assert.NotNull(await ScalingLeaderClient.PendingCallsAsync(clients.Object, "self", inventory,
                options, "default", limit.Token));
        }
        Assert.Equal(["HTTP/2", "HTTP/1.1", "HTTP/2"], protocols);
    }

    [Theory]
    [InlineData("admission")]
    [InlineData("stream")]
    [InlineData("scrape")]
    [InlineData("expired")]
    [InlineData("minimum")]
    [InlineData("removed")]
    [InlineData("dependency")]
    [InlineData("equivalent")]
    public async Task Reduction_checks_the_inputs_at_the_last_peer_reply(string change)
    {
        using var last = new Peer();
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(last, false));
        var fixture = new ScalingTestFixture(clients: clients.Object);
        var self = new PodInformation(fixture.Tracker.NodeId, true, true, "10.0.0.1", "slimfaas", [5000]);
        var first = self with { Name = "first", Ip = "10.0.0.2" };
        var follower = self with { Name = "follower", Ip = "10.0.0.3" };
        var target = new DeploymentInformation("target", "default", [], new(), 1,
            Admission: change == "admission" ? new() { Sync = new(AdmissionMode.Local) } : null,
            Scale: change is "scrape" or "expired" ? fixture.Config : null);
        var caller = new DeploymentInformation("api", "default", [], new(), 1);
        fixture.Http.SetTickLastCall("api", fixture.Time.Now.Ticks);
        fixture.Scrape(0, "target");
        async Task Publish(params DeploymentInformation[] functions)
        {
            var inventory = new DeploymentsInformations(functions, new(3, [self, first, follower]), []);
            fixture.Kubernetes.Setup(k => k.ListFunctionsAsync(It.IsAny<string>(), It.IsAny<DeploymentsInformations>()))
                .ReturnsAsync(inventory);
            await fixture.Replicas.SyncDeploymentsAsync("default");
        }
        await Publish(target, caller);
        fixture.Admission.Retain(fixture.Replicas.Deployments, 1, self.Name);
        var report = new AdmissionReport("first", [], 1, 0, 1, 1, fixture.Admission.Now, true);
        fixture.Admission.Exchange(report, 1);
        fixture.Admission.Exchange(report with { Node = "follower" }, 1);
        var pass = fixture.Replicas.CheckScaleAsync("default");
        Assert.Equal(2, last.Calls);
        Assert.False(pass.IsCompleted);
        switch (change)
        {
            case "admission":
                fixture.Admission.Exchange(report with { Reset = false, Sequence = 2,
                    Demand = new() { ["target"] = new(0, 1) } }, 1);
                break;
            case "stream":
                var state = new SlimDataState(
                    ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
                    ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
                    ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
                foreach (var action in new[] { DurableStreamAction.Configure, DurableStreamAction.Subscribe, DurableStreamAction.Append })
                    DurableStreamStore.Apply(new() { Action = action, Stream = "orders", Function = "target",
                        NewId = Guid.NewGuid().ToString("N"), NowTicks = fixture.Time.Now.Ticks }, state);
                fixture.StreamDemand.SetReader(() => new SlimDataPayload
                    { KeyValues = state.KeyValues, Hashsets = state.Hashsets, Queues = state.Queues });
                Assert.Equal(1, fixture.StreamDemand.Capture()["target"]);
                break;
            case "scrape":
                fixture.Time.Now = fixture.Time.Now.AddSeconds(1);
                fixture.Scrape(40, "target");
                break;
            case "expired":
                fixture.Time.Now = fixture.Time.Now.AddHours(1);
                break;
            case "minimum": await Publish(target with { ReplicasMin = 1 }, caller); break;
            case "removed": await Publish(caller); break;
            case "dependency": await Publish(target, caller with { DependsOn = ["target"] }); break;
            case "equivalent": await Publish(target with { ResourceVersion = "updated", Pods = [] }, caller); break;
        }
        last.Response.SetResult(new() { Content = new StringContent("[]") });
        await pass;
        Assert.Equal(2, last.Calls);
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "target" && r.Replicas == 0)),
            change == "equivalent" ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task Committed_end_after_the_leader_read_still_gets_the_full_idle_window()
    {
        using var last = new Peer();
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(last, false));
        var leader = new ScalingTestFixture(clients: clients.Object);
        var follower = new HistoryHttpMemoryService();
        var self = new PodInformation(leader.Tracker.NodeId, true, true, "10.0.0.1", "slimfaas", [5000]);
        var peer = self with { Name = "first", Ip = "10.0.0.2" };
        leader.Kubernetes.Setup(k => k.ListFunctionsAsync(It.IsAny<string>(), It.IsAny<DeploymentsInformations>()))
            .ReturnsAsync(new DeploymentsInformations(
                [new("api", "default", [], new(), 1, TimeoutSecondBeforeSetReplicasMin: 5)], new(2, [self, peer]), []));
        await leader.Replicas.SyncDeploymentsAsync("default");
        leader.Time.Now = DateTimeOffset.UtcNow;
        leader.Http.ConfirmView(["api"], default, default);
        follower.BeginActiveCall("api");
        follower.EndActiveCall("api");
        long end = follower.GetTicksLastCall("api");
        var state = new SlimDataPayload { KeyValues = ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty
            .Add("TicksLastCall:api", MemoryPack.MemoryPackSerializer.Serialize(end)) };
        leader.Http.ReadApplied = follower.ReadApplied = () => state;
        Assert.Empty(follower.PendingCalls());

        // Deliberately leave the leader's next periodic read pending.
        await leader.Replicas.CheckScaleAsync("default");
        leader.Kubernetes.Verify(k => k.ScaleAsync(It.IsAny<ReplicaRequest>()), Times.Never());
        leader.Http.SetTickLastCall("api", end);
        leader.Time.Now = new DateTimeOffset(end, TimeSpan.Zero).AddMilliseconds(4999);
        leader.Http.ConfirmView(["api"], default, default);
        await leader.Replicas.CheckScaleAsync("default");
        leader.Kubernetes.Verify(k => k.ScaleAsync(It.IsAny<ReplicaRequest>()), Times.Never());
        leader.Time.Now = leader.Time.Now.AddMilliseconds(2);
        await leader.Replicas.CheckScaleAsync("default");
        leader.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas == 0)), Times.Once);
    }

    private sealed class Peer : HttpMessageHandler
    {
        internal int Calls;
        internal readonly TaskCompletionSource<HttpResponseMessage> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (request.RequestUri!.PathAndQuery == "/internal/scaling/activity?node=first")
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent("[]") });
            Assert.Equal("/internal/scaling/activity?node=follower", request.RequestUri!.PathAndQuery);
            return Response.Task.WaitAsync(cancellationToken);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reductions_share_one_live_check_and_stop_waiting_for_a_departed_gateway(bool respond)
    {
        using var peer = new Peer();
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(peer, false));
        var fixture = new ScalingTestFixture(clients: clients.Object);
        var functions = new List<DeploymentInformation>
        {
            new("api", "default", [], new(), 1, DependsOn: ["cache"]),
            new("cache", "default", [], new(), 1),
            new("global", "default", [], new(), 1, ReplicasStartAsSoonAsOneFunctionRetrieveARequest: true),
            new("idle", "default", [], new(), 1),
            new("wake", "default", [], new(), 0)
        };
        var self = new PodInformation(fixture.Tracker.NodeId, true, true, "10.0.0.1", "slimfaas", [5000]);
        var follower = new PodInformation("follower", true, false, "10.0.0.2", "slimfaas", [5000]);
        async Task Discover(IList<PodInformation> gateways)
        {
            fixture.Kubernetes.Setup(k => k.ListFunctionsAsync(It.IsAny<string>(), It.IsAny<DeploymentsInformations>()))
                .ReturnsAsync(new DeploymentsInformations(functions, new(gateways.Count, gateways), []));
            await fixture.Replicas.SyncDeploymentsAsync("default");
        }
        await Discover([self, follower]);
        fixture.Http.ConfirmView(["api", "cache", "global", "idle", "wake"], default, default);
        var first = fixture.Replicas.CheckScaleAsync("default");
        Assert.Equal(1, peer.Calls);
        if (respond) peer.Response.SetResult(new() { Content = new StringContent("[\"api\"]") });
        else peer.Response.SetException(new HttpRequestException("peer unavailable"));
        await first;
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment != "idle")), Times.Never);
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "idle")),
            respond ? Times.Once() : Times.Never());

        await Discover([self]);
        await fixture.Replicas.CheckScaleAsync("default");
        fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Deployment == "api" && r.Replicas == 0)), Times.Once);
        Assert.Equal(1, peer.Calls);
    }
}
