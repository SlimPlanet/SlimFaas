using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using MemoryPack;
using Microsoft.AspNetCore.Http;
using SlimData.ClusterFiles;
using SlimFaas.Endpoints;
using SlimFaas.Options;
using DotNext;
using DotNext.Net.Cluster.Consensus.Raft;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SlimFaas.Jobs;
using SlimFaas.Local;
using SlimFaas.WebSocket;
using Moq;
using SlimData;
using SlimData.Commands;
using SlimFaas.Database;
using SlimFaas.Kubernetes;

namespace SlimFaas.Tests;

public sealed class HttpAdmissionGatewayTests
{
    private static readonly PodInformation Pod = new("worker-1", true, true, "10.0.0.1", "worker", [80])
    {
        Uid = "A", EndpointUrl = "http://10.0.0.1:80"
    };

    // Exercise the gateway against the actual commit and proof checks with a controllable Raft term.
    private sealed class Gateway
    {
        internal readonly SlimDataState Data = new(
            ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
            ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
            ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
        internal readonly AdmissionState State;
        internal readonly Mock<IDatabaseService> Database = new(MockBehavior.Strict);
        internal readonly Mock<ISlimFaasQueue> Queue = new(MockBehavior.Strict);
        internal readonly Mock<IRaftCluster> Cluster = new();
        internal readonly HttpAdmission Service;
        internal readonly Mock<IReplicasService> Replicas = new();
        internal readonly Mock<IClusterFileSync> Files = new();
        internal readonly Mock<ISendClient> Sender = new(MockBehavior.Strict);
        internal DeploymentInformation Function;
        internal HttpBudget Budget => HttpAdmissionStore.Read(Data.CapturePayload(), "worker")!;

        internal Gateway(AdmissionMode mode, int pending = 0, TimeProvider? clock = null, IHostApplicationLifetime? lifetime = null,
            AdmissionState? shared = null)
        {
            State = shared ?? new(clock);
            State.ReadQueues = Data.CapturePayload;
            Function = new("worker", "local", [Pod], new(), 1, EndpointReady: true, Admission: new()
            {
                Sync = new(mode, pending, 5), Shared = new() { MaxConcurrencyQuery = "max(limit)" }
            });
            var replicas = Replicas;
            replicas.SetupGet(r => r.Deployments).Returns(() => new DeploymentsInformations([Function], new(1, []), []));
            var supplier = new Mock<ISupplier<SlimDataPayload>>();
            supplier.Setup(s => s.Invoke()).Returns(Data.CapturePayload);
            Cluster.SetupGet(c => c.AuditTrail.Term).Returns(1L);
            Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.IsAny<HttpAdmissionMutation>()))
                .ReturnsAsync((HttpAdmissionMutation command) => Apply(command));
            Service = new HttpAdmission(State, replicas.Object, Database.Object, supplier.Object, Cluster.Object,
                Microsoft.Extensions.Options.Options.Create(new SlimFaas.Options.SlimFaasOptions()), NullLogger<HttpAdmission>.Instance, lifetime);
            State.Publish(new("worker", "A", 1, 1, State.Now, 5000, 1, true, false, Function.Admission!.Shared.Version));
            if (Function.Admission!.Strict)
                Apply(new()
                {
                    Function = "worker", Term = 1, Revision = 1, Maximum = 1,
                    Pods = [new(Pod.Ip, "A", 1, true, true)]
                });
        }

        internal SlimDataBatchOperationResult Apply(HttpAdmissionMutation command)
        {
            HttpAdmissionStore.Validate(command);
            var result = new SlimDataBatchOperationResult();
            HttpAdmissionStore.Apply(command, Data, State.Clock.GetUtcNow().Ticks, result);
            return result;
        }

        internal SlimQueuesWorker Worker(SlimDataQueueSignal? signal = null, ISendClient? sender = null, IMasterService? master = null)
        {
            var ready = new Mock<ISlimDataStatus>();
            ready.Setup(s => s.WaitForReadyAsync()).Returns(Task.CompletedTask);
            return new(Queue.Object, Replicas.Object, new(), NullLogger<SlimQueuesWorker>.Instance, sender ?? Sender.Object,
                ready.Object, master ?? Mock.Of<IMasterService>(m => m.IsMaster), Files.Object, Database.Object,
                Microsoft.Extensions.Options.Options.Create(new WorkersOptions { QueuesDelayMilliseconds = 20 }),
                new(), signal, admission: Service);
        }

        internal async Task<IList<QueueData>> ReserveAsync(int count = 1, bool managed = false, bool offloaded = true, bool retry = false, bool inlineLast = false, int retryStatus = 0, int timeout = 2)
        {
            long now = State.Clock.GetUtcNow().Ticks;
            if (managed)
                DeadLetterStateMachine.Apply(new()
                {
                    Action = DeadLetterAction.Policy, Function = "worker", NowTicks = now,
                    Policy = new() { Enabled = true, MaxAgeSeconds = 600, MaxLength = 100 }
                }, Data);
            if (count > 1 && Function.Admission!.Strict)
            {
                Apply(new()
                {
                    Function = "worker", Term = 1, Revision = 2, Maximum = count,
                    Pods = [new(Pod.Ip, "A", count, true, true)]
                });
                State.Publish(new("worker", "A", 1, 2, State.Now, 5000, count, true, false, Function.Admission!.Shared.Version));
            }
            var batch = new ListLeftPushBatchCommand { Items = [] };
            for (int i = 0; i < count; i++)
            {
                string id = $"job-{i}";
                string file = $"file-{i}";
                var request = new CustomRequest([], null, "worker", "/work", "POST", "", offloaded && !(inlineLast && i == count - 1) ? file : null);
                batch.Items.Add(new()
                {
                    Key = "Queue:worker", Identifier = id, NowTicks = now,
                    Value = MemoryPackSerializer.Serialize(request), RetryTimeout = timeout,
                    Retries = retry ? [1] : [], HttpStatusCodesWorthRetrying = retryStatus == 0 ? [500, 504] : [retryStatus]
                });
                Database.Setup(d => d.GetAsync(DataFileKeys.MetaKey(file))).ReturnsAsync(
                    MemoryPackSerializer.Serialize(new DataSetMetadata("sha", 10, "text/plain", file)));
            }
            await SlimDataInterpreter.DoListLeftPushBatchAsync(batch, Data);
            if (!Function.Admission!.Strict)
            {
                var popped = new SlimDataBatchOperationResult();
                SlimDataInterpreter.Pop(new()
                {
                    Key = "Queue:worker", NowTicks = now, Count = count, TransactionId = "default-pop",
                    ReservedIps = Enumerable.Repeat(Pod.Ip, count).ToArray()
                }, Data, popped);
                foreach (var item in popped.QueueItems!)
                    item.ProducerToken = StreamPublication.Token("worker", item.Id, item.TryNumber, "default-pop");
                return popped.QueueItems;
            }
            var result = await Service.DequeueAsync(Function, Queue.Object, [], count);
            Assert.Equal(count, result.Count);
            return result;
        }

        internal Task<DispatchLease> Enter(CancellationToken token = default) => Service.EnterAsync(Function, token);
    }

    [Theory]
    [InlineData(2, 1, 0, 0)]
    [InlineData(3, 2, 0, 0)]
    [InlineData(4, 2, 0, 0)]
    [InlineData(5, 3, 1, 0)]
    [InlineData(8, 4, 2, 0)]
    [InlineData(5, 2, 0, 1)]
    [InlineData(4, 2, 0, 2)]
    public async Task Partial_pop_rotates_actual_http_destinations(int pods, int visible, int arriving, int occupied)
    {
        var gateway = new Gateway(AdmissionMode.Default);
        var targets = Enumerable.Range(1, pods).Select(i => Pod with
        {
            Name = $"worker-{i}", Uid = $"uid-{i}", Ip = $"10.0.0.{i}", EndpointUrl = null
        }).ToArray();
        gateway.Function = gateway.Function with
        {
            Replicas = pods, Pods = targets, NumberParallelRequest = pods * 2, NumberParallelRequestPerPod = 2
        };
        if (occupied > 0)
        {
            await PushAsync("existing", occupied);
            SlimDataInterpreter.Pop(new()
            {
                Key = "Queue:worker", NowTicks = DateTime.UtcNow.Ticks, Count = occupied,
                TransactionId = "existing", ReservedIps = Enumerable.Repeat(targets[0].Ip, occupied).ToArray()
            }, gateway.Data, new());
        }

        // Hold the snapshot fixed while another producer commits to the real queue.
        var adapter = new SlimFaasQueue(gateway.Database.Object);
        int cycle = 0, offered = 0;
        gateway.Database.Setup(db => db.ListRightPopAsync("Queue:worker", It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<IList<string>?>()))
            .ReturnsAsync((string key, string transaction, int count, IList<string>? proposed) =>
            {
                offered = count;
                var result = new SlimDataBatchOperationResult();
                SlimDataInterpreter.Pop(new()
                {
                    Key = key, TransactionId = transaction, NowTicks = DateTime.UtcNow.Ticks,
                    Count = count, ReservedIps = proposed!.ToArray()
                }, gateway.Data, result);
                return (IList<QueueData>?)result.QueueItems;
            });
        gateway.Queue.Setup(q => q.DequeueAsync("worker", It.IsAny<int>(), It.IsAny<IList<string>?>()))
            .Returns(async (string key, int count, IList<string>? proposed) =>
            {
                if (arriving > 0 && cycle < 400) await PushAsync($"late-{cycle}", arriving);
                return await adapter.DequeueAsync(key, count, proposed);
            });
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(() =>
            SlimDataService.BuildQueueDispatchState(gateway.Data.CapturePayload(), "Queue:worker", DateTime.UtcNow.Ticks));
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        using var client = RecordingClient(actual);
        using var worker = gateway.Worker(sender: PodSender(client));
        var progress = new Dictionary<string, SlimQueuesWorker.DispatchProgress>(StringComparer.Ordinal);
        var active = new Dictionary<string, Dictionary<string, TrackedHttpRequest>>(StringComparer.Ordinal);
        var awaiting = new Dictionary<string, List<Awaiting202Request>>(StringComparer.Ordinal);
        Task Tick() => worker.DoOneCycleAsync(progress, active, awaiting, CancellationToken.None);
        for (; cycle < 400; cycle++)
        {
            await PushAsync($"batch-{cycle}", visible);
            await Tick();
            Assert.Equal(visible == 1 ? 1 : Math.Min(visible * 2, pods * 2 - occupied), offered);
            Assert.Equal((cycle + 1) * (visible + arriving), actual.Count);
            var queue = gateway.Data.Queue("Queue:worker");
            Assert.Equal(visible + arriving + occupied, queue.Count);
            Assert.All(targets, pod => Assert.InRange(queue.Running(DateTime.UtcNow.Ticks, pod.Ip), 0, 2));
            foreach (var item in queue.Active.Where(row => !row.Id.StartsWith("existing", StringComparison.Ordinal)))
                Assert.Equal(item.GetLastReservedIp(), actual[item.Id]);
            await Tick();
            Assert.Equal(occupied, gateway.Data.Queue("Queue:worker").Count);
        }
        int[] counts = targets.Select(pod => actual.Values.Count(ip => ip == pod.Ip)).ToArray();
        if (occupied > 0) Assert.Equal(0, counts[0]);
        int[] equal = occupied > 0 ? counts[1..] : counts;
        Assert.True(equal.Max() - equal.Min() <= 1, $"Transport counts [{string.Join(", ", counts)}]");

        // A new inventory replaces every target, contracts the global limit
        // and leaves only one usable slot in addition to pre-existing work.
        var replacement = Pod with { Ip = "10.0.1.1", EndpointUrl = null, Uid = "replacement" };
        gateway.Function = gateway.Function with
        {
            Pods = [replacement, Pod with { Ready = false }], Replicas = 2,
            NumberParallelRequest = occupied + 1, NumberParallelRequestPerPod = occupied + 1
        };
        await PushAsync("replacement", 2);
        await Tick();
        Assert.Equal(1, offered);
        Assert.Equal(replacement.Ip, actual["replacement-0"]);
        Assert.False(actual.ContainsKey("replacement-1"));
        gateway.Function = gateway.Function with { NumberParallelRequest = occupied + 2, NumberParallelRequestPerPod = occupied + 2 };
        await Tick();
        Assert.Equal(replacement.Ip, actual["replacement-1"]);
        await Tick();
        Assert.Equal(occupied, gateway.Data.Queue("Queue:worker").Count);

        async Task PushAsync(string prefix, int count)
        {
            var batch = new ListLeftPushBatchCommand { Items = [] };
            for (int i = 0; i < count; i++)
                batch.Items.Add(WorkItem($"{prefix}-{i}"));
            await SlimDataInterpreter.DoListLeftPushBatchAsync(batch, gateway.Data);
        }
    }

    private static ListLeftPushBatchCommand.BatchItem WorkItem(string id) => new()
    {
        Key = "Queue:worker", Identifier = id, NowTicks = DateTime.UtcNow.Ticks, RetryTimeout = 120,
        Value = MemoryPackSerializer.Serialize(new CustomRequest([], [1], "worker", "/work", "POST", "")),
        Retries = [], HttpStatusCodesWorthRetrying = []
    };

    private static HttpClient RecordingClient(Dictionary<string, string> actual) =>
        new(new HttpMessageHandlerStub(request =>
        {
            actual.Add(request.Headers.GetValues(SlimQueuesWorker.SlimfaasElementId).Single(), request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }));

    private static SendClient PodSender(HttpClient client) => new(client, NullLogger<SendClient>.Instance,
        Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions()), Mock.Of<INamespaceProvider>(), new());

    [Theory]
    [InlineData(AdmissionMode.Strict)]
    [InlineData(AdmissionMode.Local)]
    public async Task Eligible_equal_pods_share_committed_async_admissions(AdmissionMode mode)
    {
        var fixture = new RoutingFixture(mode);
        var gateway = fixture.Gateway;
        gateway.Function = gateway.Function with
        {
            NumberParallelRequest = 2, NumberParallelRequestPerPod = 1,
            Admission = gateway.Function.Admission! with { Async = new(true) }
        };
        fixture.Sample("A", 1);
        fixture.Sample("B", 1);
        fixture.Sample("C", 1);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(() =>
            SlimDataService.BuildQueueDispatchState(gateway.Data.CapturePayload(), "Queue:worker", gateway.State.Clock.GetUtcNow().Ticks));
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        using var client = RecordingClient(actual);
        using var worker = gateway.Worker(sender: PodSender(client));
        var progress = new Dictionary<string, SlimQueuesWorker.DispatchProgress>(StringComparer.Ordinal);
        var active = new Dictionary<string, Dictionary<string, TrackedHttpRequest>>(StringComparer.Ordinal);
        for (int i = 0; i < 120; i++)
        {
            var item = WorkItem($"filtered-{i}");
            await SlimDataInterpreter.DoListLeftPushBatchAsync(new() { Items = [item] }, gateway.Data);
            await worker.DoOneCycleAsync(progress, active, [], CancellationToken.None);
            Assert.Equal(gateway.Data.Queue("Queue:worker").Find(item.Identifier)!.GetLastReservedIp(), actual[item.Identifier]);
            await worker.DoOneCycleAsync(progress, active, [], CancellationToken.None);
            Assert.Equal(0, gateway.Data.Queue("Queue:worker").Count);
        }
        int[] counts = gateway.Function.Pods.Select(p => actual.Values.Count(ip => ip == p.Ip)).ToArray();
        Assert.True(counts.All(count => count == 40), $"Transport counts [{string.Join(", ", counts)}]");
    }

    [Theory]
    [InlineData(AdmissionMode.Local, false)]
    [InlineData(AdmissionMode.Local, true)]
    [InlineData(AdmissionMode.Strict, false)]
    [InlineData(AdmissionMode.Strict, true)]
    public async Task Sync_activity_identifies_the_admitted_replica_on_both_hops(AdmissionMode mode, bool fail)
    {
        var gateway = new Gateway(mode);
        if (mode == AdmissionMode.Local)
            gateway.Function = gateway.Function with { Pods = [Pod with { RoutingKey = Pod.Name }] };
        var tracker = new NetworkActivityTracker();
        using var client = new HttpClient(new HttpMessageHandlerStub((_, _) =>
            fail ? throw new HttpRequestException("Response lost") : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var sender = new SendClient(client, NullLogger<SendClient>.Instance,
            Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions()), Mock.Of<INamespaceProvider>(), tracker);
        await using var services = new ServiceCollection().AddSingleton(gateway.Service).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = "POST";

        var result = await SyncFunctionEndpoints.HandleSyncFunction("worker", "/work", context,
            NullLogger<SyncFunction>.Instance, new(), sender, gateway.Replicas.Object, Mock.Of<IJobService>(),
            Mock.Of<IWebSocketSendClient>(), Mock.Of<IWebSocketFunctionRepository>(), tracker);

        if (fail) Assert.Equal(503, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        else Assert.Same(Results.Empty, result);
        var events = tracker.GetRecent().Where(e => e.Target == "worker").Select(StatusStreamPrivacy.ForBrowser).ToArray();
        var pod = Assert.Single(StatusStreamPrivacy.ForBrowser(FunctionEndpointsHelpers.MapToFunctionStatusDetailed(gateway.Function)).Pods);
        string target = mode == AdmissionMode.Local ? pod.Name : pod.Identity;
        Assert.Collection(events,
            sent => Assert.Equal(NetworkActivityTracker.EventTypes.RequestOut, sent.Type),
            ended => Assert.Equal(NetworkActivityTracker.EventTypes.RequestEnd, ended.Type));
        Assert.All(events, e => Assert.Equal(target, e.TargetPod));
        Assert.Equal(events[0].Id, events[1].CorrelationId);
    }

    [Theory]
    [InlineData(AdmissionMode.Local)]
    [InlineData(AdmissionMode.Strict)]
    public async Task Releasing_a_slot_wakes_one_waiter_and_cancellation_removes_it(AdmissionMode mode)
    {
        var gateway = new Gateway(mode, pending: 1);
        var first = await gateway.Enter();
        Assert.Equal(Pod.EndpointUrl, first.BaseUrl);
        using var cancellation = new CancellationTokenSource();
        var cancelled = gateway.Enter(cancellation.Token);
        Assert.Equal(new HttpDemand(1, 1), gateway.State.Demand("worker"));
        Assert.Equal(429, (await gateway.Enter()).Error);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(new HttpDemand(0, 1), gateway.State.Demand("worker"));

        var next = gateway.Enter();
        Assert.False(next.IsCompleted);
        await gateway.Service.FinishAsync("worker", first, false);
        var second = await next.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("A", second.Uid);
        Assert.Equal(new HttpDemand(0, 1), gateway.State.Demand("worker"));
        await gateway.Service.FinishAsync("worker", second, false);
        Assert.Equal(0, gateway.State.Demand("worker").Total);
        if (mode == AdmissionMode.Local) gateway.Database.VerifyNoOtherCalls();
        else Assert.Empty(gateway.Budget.Slots);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Utc { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Utc;
        public long Elapsed { get; set; }
        public override long GetTimestamp() => Elapsed;
    }

    private sealed class RoutingFixture
    {
        internal readonly ManualClock Clock = new();
        internal readonly Gateway Gateway;
        private readonly Dictionary<string, PodEvaluator> _evaluators;
        private long _sequence = 1;

        internal RoutingFixture(AdmissionMode mode)
        {
            Gateway = new(mode, clock: Clock);
            var shared = new SharedAdmission { MaxConcurrencyQuery = "max(limit)", Rules = [new("max(depth)", 5, 1)] };
            Gateway.Function = Gateway.Function with
            {
                Replicas = 3,
                Pods =
                [
                    Pod,
                    Pod with { Name = "worker-2", Uid = "B", Ip = "10.0.0.2", EndpointUrl = "http://10.0.0.2:80" },
                    Pod with { Name = "worker-3", Uid = "C", Ip = "10.0.0.3", EndpointUrl = "http://10.0.0.3:80" }
                ],
                Admission = Gateway.Function.Admission! with { Shared = shared }
            };
            _evaluators = Gateway.Function.Pods.ToDictionary(p => p.Uid!, _ => new PodEvaluator(shared), StringComparer.Ordinal);
        }

        internal void Sample(string uid, int limit, int depth = 0, int intervalMs = 1000)
        {
            var state = Gateway.State;
            Assert.True(state.Publish(_evaluators[uid].Evaluate("worker", uid, 1, ++_sequence, state.Now,
                intervalMs, new Dictionary<string, double> { ["limit"] = limit, ["depth"] = depth })));
            if (Gateway.Function.Admission!.Strict && AdmissionWorker.Configuration(state,
                    Gateway.Replicas.Object.Deployments, Gateway.Function, Gateway.Budget, 1) is { } update)
                Assert.True(Gateway.Apply(update).Applied);
        }

        internal FunctionStatusDetailed Dashboard() => AdmissionDashboard.ForBrowser(
            [FunctionEndpointsHelpers.MapToFunctionStatusDetailed(Gateway.Function)],
            Gateway.Replicas.Object.Deployments, Gateway.State)[0];

        // Check the actual transport destinations, completing each HTTP request
        // (including its Strict release) before admitting the next one.
        internal async Task AssertDispatchesAsync(string expected)
        {
            var tracker = new NetworkActivityTracker();
            var load = Gateway.State.Load("worker");
            int baseline = load.Snapshot().Executing;
            var before = Dashboard();
            List<string> sent = [];
            using var client = new HttpClient(new HttpMessageHandlerStub(request =>
            {
                sent.Add(Gateway.Function.Pods.Single(p => p.Ip == request.RequestUri!.Host).Uid!);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }));
            var sender = new SendClient(client, NullLogger<SendClient>.Instance,
                Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions()), Mock.Of<INamespaceProvider>(), tracker);
            await using var services = new ServiceCollection().AddSingleton(Gateway.Service).BuildServiceProvider();
            for (int i = 0; i < expected.Length; i++)
            {
                var context = new DefaultHttpContext { RequestServices = services };
                context.Request.Method = "POST";
                var result = await SyncFunctionEndpoints.HandleSyncFunction("worker", "/work", context,
                    NullLogger<SyncFunction>.Instance, new(), sender, Gateway.Replicas.Object, Mock.Of<IJobService>(),
                    Mock.Of<IWebSocketSendClient>(), Mock.Of<IWebSocketFunctionRepository>(), tracker);
                Assert.Same(Results.Empty, result);
                Assert.Equal(baseline, load.Snapshot().Executing);
                if (Gateway.Function.Admission!.Strict) Assert.Equal(baseline, Gateway.Budget.Grants.Count);
            }
            Assert.Equal(expected, string.Concat(sent));
            var after = Dashboard();
            Assert.Equal(before.Admission!.Dispatches + sent.Count, after.Admission!.Dispatches);
            for (int i = 0; i < after.Pods.Count; i++)
            {
                string uid = Gateway.Function.Pods[i].Uid!;
                Assert.Equal(before.Pods[i].Admission!.Dispatches + sent.Count(target => target == uid),
                    after.Pods[i].Admission!.Dispatches);
            }
        }
    }

    [Theory]
    [InlineData(AdmissionMode.Local)]
    [InlineData(AdmissionMode.Strict)]
    public async Task Tied_replicas_rotate_past_a_paused_pod_and_include_it_after_recovery(AdmissionMode mode)
    {
        var fixture = new RoutingFixture(mode);
        fixture.Sample("A", 8);
        fixture.Sample("B", 8);
        fixture.Sample("C", 8);
        await fixture.AssertDispatchesAsync("ABCABC");
        fixture.Sample("B", 8, depth: 5);
        await fixture.AssertDispatchesAsync("ACACAC");
        fixture.Sample("B", 8, depth: 2);
        await fixture.AssertDispatchesAsync("AC");
        fixture.Sample("B", 8, depth: 1);
        await fixture.AssertDispatchesAsync("ABCABC");
    }

    [Theory]
    [InlineData(AdmissionMode.Local)]
    [InlineData(AdmissionMode.Strict)]
    public async Task Full_paused_and_stale_replicas_cannot_dispatch_until_they_recover(AdmissionMode mode)
    {
        var fixture = new RoutingFixture(mode);
        var gateway = fixture.Gateway;
        fixture.Sample("A", 1);
        fixture.Sample("B", 8, depth: 5);
        fixture.Sample("C", 8, intervalMs: 250);
        var held = await gateway.Enter();
        Assert.Equal("A", held.Uid);
        await fixture.AssertDispatchesAsync("CC");
        fixture.Clock.Utc = fixture.Clock.Utc.AddMilliseconds(500);
        Assert.Equal(429, (await gateway.Enter()).Error);
        var blocked = fixture.Dashboard();
        Assert.Equal(0, blocked.Admission!.Remaining);
        Assert.Equal(["Full", "Paused", "Stale"], blocked.Pods.Select(p => p.Admission!.State));
        Assert.Equal([0L, 0L, 2L], blocked.Pods.Select(p => p.Admission!.Dispatches));
        fixture.Sample("C", 8);
        await fixture.AssertDispatchesAsync("CC");
        await gateway.Service.FinishAsync("worker", held, false);
        fixture.Sample("B", 8, depth: 1);
        await fixture.AssertDispatchesAsync("ABC");
    }

    [Theory]
    [InlineData(AdmissionMode.Local)]
    [InlineData(AdmissionMode.Strict)]
    public async Task Equal_utilization_rotates_but_unequal_load_still_prefers_fewer_calls(AdmissionMode mode)
    {
        var fixture = new RoutingFixture(mode);
        var gateway = fixture.Gateway;
        fixture.Sample("A", 1);
        fixture.Sample("B", 4);
        // C has no sample. Establish one live call on A and two on B.
        var first = await gateway.Enter();
        var second = await gateway.Enter();
        var third = await gateway.Enter();
        Assert.Equal(("A", "B", "B"), (first.Uid, second.Uid, third.Uid));
        fixture.Sample("A", 2);
        await fixture.AssertDispatchesAsync("ABABAB");
        fixture.Sample("B", 8);
        await fixture.AssertDispatchesAsync("AAAA");
        foreach (var lease in new[] { first, second, third })
            await gateway.Service.FinishAsync("worker", lease, false);
        if (mode == AdmissionMode.Strict) Assert.Empty(gateway.Budget.Slots);
    }

    [Fact]
    public async Task A_newly_ready_default_pod_cannot_take_a_request_after_the_deadline()
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Default, 1, clock);
        gateway.Function = gateway.Function with { EndpointReady = false };
        var wait = gateway.Enter();
        Assert.False(wait.IsCompleted);
        clock.Elapsed = 6 * clock.TimestampFrequency;
        gateway.Function = gateway.Function with { EndpointReady = true };
        gateway.State.Changed.Pulse();
        var refused = await wait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(503, refused.Error);
        Assert.Null(refused.BaseUrl);
        Assert.Equal(0, gateway.State.Demand("worker").Total);
    }

    [Fact]
    public async Task Persistent_batch_saturation_does_not_hold_completion_or_lose_the_release()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var lease = await gateway.Enter();
        var release = lease.Reservation! with { Action = HttpAdmissionAction.Release };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int applied = 0;
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(release)).Returns(() =>
        {
            if (!ready.Task.IsCompleted) throw new BatchQueueFullException("full");
            var result = gateway.Apply(release);
            Interlocked.Increment(ref applied);
            recovered.TrySetResult();
            return Task.FromResult(result);
        });
        try
        {
            await Task.WhenAll(gateway.Service.FinishAsync("worker", lease, false),
                gateway.Service.FinishAsync("worker", lease, false)).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Single(gateway.Budget.Slots);
            Assert.Equal(429, (await gateway.Enter()).Error);
        }
        finally { ready.TrySetResult(); }
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(gateway.Budget.Slots);
        Assert.Equal(1, applied);
    }

    [Fact]
    public async Task Abandoned_acquisition_releases_the_exact_claim_if_it_commits_late()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var commit = new TaskCompletionSource<SlimDataBatchOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource<HttpAdmissionMutation>(TaskCreationOptions.RunContinuationsAsynchronously);
        HttpAdmissionMutation? pending = null;
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.IsAny<HttpAdmissionMutation>()))
            .Returns((HttpAdmissionMutation command) =>
            {
                if (command.Action == HttpAdmissionAction.Acquire)
                {
                    pending = command;
                    return commit.Task;
                }
                var result = gateway.Apply(command);
                released.SetResult(command);
                return Task.FromResult(result);
            });
        using var cancellation = new CancellationTokenSource();
        var request = gateway.Enter(cancellation.Token);
        Assert.NotNull(pending);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Equal(0, gateway.State.Demand("worker").Total);
        Assert.False(released.Task.IsCompleted);

        commit.SetResult(gateway.Apply(pending));
        Assert.Equal(pending with { Action = HttpAdmissionAction.Release },
            await released.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Empty(gateway.Budget.Slots);
    }

    [Fact]
    public async Task Lost_consensus_or_a_new_term_prevents_dispatch_and_an_unknown_outcome_remains_charged()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        gateway.Cluster.SetupGet(c => c.ConsensusToken).Returns(new CancellationToken(true));
        Assert.Equal(429, (await gateway.Enter()).Error);
        gateway.Cluster.SetupGet(c => c.ConsensusToken).Returns(CancellationToken.None);
        gateway.Cluster.SetupGet(c => c.AuditTrail.Term).Returns(2L);
        Assert.Equal(429, (await gateway.Enter()).Error);
        gateway.Database.VerifyNoOtherCalls();

        gateway.Cluster.SetupGet(c => c.AuditTrail.Term).Returns(1L);
        var lease = await gateway.Enter();
        Assert.NotNull(lease.Reservation);
        await gateway.Service.FinishAsync("worker", lease, true);
        Assert.True(Assert.Single(gateway.Budget.Slots).Uncertain);
        Assert.Equal(429, (await gateway.Enter()).Error);
        Assert.Equal(0, gateway.State.Demand("worker").Total);
    }

    [Theory]
    [InlineData(AdmissionMode.Default)]
    [InlineData(AdmissionMode.Local)]
    public async Task Unsent_metric_filtered_work_can_be_popped_again_without_losing_a_try(AdmissionMode mode)
    {
        var clock = new ManualClock();
        var gateway = new Gateway(mode, clock: clock);
        var function = gateway.Function;
        gateway.Function = function = function with { Admission = function.Admission! with { Async = new(true) } };
        await SlimDataInterpreter.DoListLeftPushBatchAsync(new()
        {
            Items = [new() { Key = "Queue:worker", Identifier = "job", NowTicks = clock.Utc.Ticks,
                Value = new byte[] { 42 }, RetryTimeout = 2, Retries = [], HttpStatusCodesWorthRetrying = [] },
                new() { Key = "Queue:worker", Identifier = "sibling", NowTicks = clock.Utc.Ticks,
                Value = new byte[] { 43 }, RetryTimeout = 2, Retries = [], HttpStatusCodesWorthRetrying = [] }]
        }, gateway.Data);
        var queue = gateway.Queue.Object;
        var first = Assert.Single(await gateway.Service.DequeueAsync(function, queue, [], 1));
        Assert.Empty(gateway.Budget.Slots);
        gateway.Function = function with { Pods = [Pod with { Uid = "replacement" }] };
        Assert.Null(gateway.Service.AsyncAddress(function, first.ReservedIp));
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.ReturnUnsent))).Returns((HttpAdmissionMutation command) =>
        {
            if (!allow.Task.IsCompleted) throw new BatchQueueFullException("full");
            var result = gateway.Apply(command);
            returned.TrySetResult();
            return Task.FromResult(result);
        });
        await gateway.Service.ReturnUnsentAsync("worker", first);
        clock.Utc = clock.Utc.AddSeconds(3);
        gateway.State.Publish(new("worker", "replacement", 1, 2, gateway.State.Now, 5000,
            1, true, false, function.Admission!.Shared.Version));
        try
        {
            var sibling = Assert.Single(await gateway.Service.DequeueAsync(gateway.Function, queue, [], 1));
            Assert.Equal("sibling", sibling.Id);
            Assert.True((await gateway.Service.CompleteAsync("worker", sibling.Id, 200,
                sibling.ProducerToken, "Http", worker: true)).Applied);
            Assert.True(gateway.Data.Queue("Queue:worker").Find("job")!.IsTimeout(clock.Utc.Ticks));
        }
        finally { allow.TrySetResult(); }
        await returned.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = Assert.Single(await gateway.Service.DequeueAsync(gateway.Function, queue, [], 1));
        Assert.Equal("job", second.Id);
        Assert.Equal(0, second.TryNumber);
        Assert.NotEqual(first.ProducerToken, second.ProducerToken);
        await gateway.Service.ReturnUnsentAsync("worker", first);
        Assert.Equal(1, gateway.Data.Queue("Queue:worker").Find("job")!.NumberOfTries());
        Assert.True((await gateway.Service.CompleteAsync("worker", second.Id, 202,
            second.ProducerToken, "Http", worker: true)).Applied);
        Assert.True((await gateway.Service.CompleteAsync("worker", second.Id, 200, null, "LegacyCallback")).Applied);
        Assert.Null(HttpAdmissionStore.Read(gateway.Data.CapturePayload(), "worker"));
    }

    [Fact]
    public async Task A_confirmed_stream_can_release_during_host_drain()
    {
        using var stop = new CancellationTokenSource();
        var gateway = new Gateway(AdmissionMode.Strict, lifetime: Mock.Of<IHostApplicationLifetime>(x => x.ApplicationStopping == stop.Token));
        var lease = await gateway.Enter();
        var next = new Gateway(AdmissionMode.Strict);
        int submissions = 0;
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.Release))).Returns((HttpAdmissionMutation command) =>
        {
            if (++submissions == 1) throw new BatchQueueFullException("full");
            return Task.FromResult(gateway.Apply(command));
        });
        stop.Cancel();
        await gateway.Service.FinishAsync("worker", lease, false);
        Assert.Equal(2, submissions);
        next.Data.Replace(gateway.Data.Capture());
        var acquired = await next.Enter();
        Assert.Equal("A", acquired.Uid);
        await next.Service.FinishAsync("worker", acquired, true);
        Assert.True(Assert.Single(next.Budget.Slots).Uncertain);
    }

    [Fact]
    public async Task Host_drain_joins_a_release_detached_before_stop()
    {
        using var stop = new CancellationTokenSource();
        var gateway = new Gateway(AdmissionMode.Strict, lifetime: Mock.Of<IHostApplicationLifetime>(
            x => x.ApplicationStopping == stop.Token));
        var lease = await gateway.Enter();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.Release))).Returns((HttpAdmissionMutation command) =>
        {
            if (!resume.Task.IsCompleted) throw new BatchQueueFullException("full");
            return Task.FromResult(gateway.Apply(command));
        });
        await gateway.Service.FinishAsync("worker", lease, false);
        Assert.Single(gateway.Budget.Slots);
        stop.Cancel();
        var drain = gateway.Service.StopAsync(CancellationToken.None);
        Assert.False(drain.IsCompleted);
        resume.SetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(gateway.Budget.Slots);
    }

    [Fact]
    public async Task Sync_wait_deadline_includes_cold_discovery_and_releases_the_unsent_claim()
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        gateway.Function = gateway.Function with
        {
            Admission = gateway.Function.Admission! with { Sync = new(AdmissionMode.Strict, 0, 1) }
        };
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.Acquire))).Returns((HttpAdmissionMutation command) =>
        {
            clock.Elapsed += clock.TimestampFrequency * 95 / 100;
            return Task.FromResult(gateway.Apply(command));
        });
        int sends = 0;
        var cache = new H2cProtocolCache(clock, (_, _, _) =>
        {
            clock.Elapsed += clock.TimestampFrequency / 5;
            return Task.FromResult<bool?>(false);
        });
        using var client = new HttpClient(new H2cNegotiationHandler(cache, useFunctionName: true)
        {
            InnerHandler = new HttpMessageHandlerStub((_, _) =>
            {
                sends++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })
        });
        var sender = new SendClient(client, NullLogger<SendClient>.Instance,
            Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions()), Mock.Of<INamespaceProvider>(), new());
        await using var services = new ServiceCollection().AddSingleton(gateway.Service).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = "POST";
        var outcome = await SyncFunctionEndpoints.HandleSyncFunction("worker", "/work", context,
            NullLogger<SyncFunction>.Instance, new(), sender, gateway.Replicas.Object, Mock.Of<IJobService>(),
            Mock.Of<IWebSocketSendClient>(), Mock.Of<IWebSocketFunctionRepository>(), new());
        Assert.Equal(503, Assert.IsAssignableFrom<IStatusCodeHttpResult>(outcome).StatusCode);
        Assert.False(context.RequestAborted.IsCancellationRequested);
        Assert.Equal(0, sends);
        Assert.Equal(0, gateway.State.Load("worker").RecentDispatches("A", gateway.State.Now));
        Assert.Empty(gateway.Budget.Slots);
        var second = await gateway.Enter();
        Assert.Equal("A", second.Uid);
        await gateway.Service.FinishAsync("worker", second, false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Admission_peers_reuse_the_private_route_across_h2c_and_a_legacy_leader(bool failedFirst)
    {
        var gateway = new Gateway(AdmissionMode.Default);
        var ports = new List<int>();
        var requests = new System.Collections.Concurrent.ConcurrentQueue<(int Port, string Protocol, string Connection)>();
        var master = new Mock<IMasterService>();
        master.SetupGet(m => m.IsMaster).Returns(true);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
            server.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
        });
        builder.Services.AddSingleton(Mock.Of<ISlimFaasPorts>(p => p.Ports == ports));
        builder.Services.AddSingleton(gateway.Replicas.Object);
        builder.Services.AddSingleton(master.Object);
        builder.Services.AddSingleton(gateway.Cluster.Object);
        builder.Services.AddSingleton(gateway.State);
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            requests.Enqueue((context.Connection.LocalPort, context.Request.Protocol, context.Connection.Id));
            await next(context);
        });
        AdmissionWorker.Map(app);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await app.StartAsync(limit.Token);
        ports.AddRange(app.Urls.Select(url => new Uri(url).Port));
        var self = Pod with { Ip = "127.0.0.1", Name = "follower", EndpointUrl = null, Ports = [3262, .. ports] };
        var options = new SlimFaasOptions { H2cPorts = [ports[1]], BaseSlimDataUrl = "http://{pod_ip}:3262" };
        var h2 = SlimFaasPeerEndpoint.Resolve(self, options, "default", preferH2c: true)!;
        var legacy = SlimFaasPeerEndpoint.Resolve(self with { Ports = [3262, ports[0]] }, options, "default", preferH2c: true)!;
        Assert.Equal(ports[1], h2.Port);
        Assert.Equal(ports[0], legacy.Port);
        Assert.Equal(ports[0], SlimFaasPeerEndpoint.Resolve(self, options, "default")!.Port);
        using var handler = AdmissionWorker.CreateHandler();
        using var client = new HttpClient(handler, disposeHandler: false);
        var reporter = new AdmissionReporter();
        var follower = new AdmissionState();
        var history = new HistoryHttpMemoryService();
        long term = 1;
        var clock = new ManualClock();
        var route = new AdmissionPeerRoute(clock);
        async Task Post(Uri endpoint)
        {
            var report = reporter.Next(follower, history, self.Name, term, self.Uid);
            byte[] bytes = await route.PostAsync(client, endpoint,
                JsonSerializer.SerializeToUtf8Bytes(report, AdmissionJson.Default.AdmissionReport), limit.Token);
            var ack = JsonSerializer.Deserialize(bytes, AdmissionJson.Default.AdmissionSnapshot)!;
            Assert.Equal(term, ack.Term);
            Assert.Equal(report.Sequence, ack.Ack);
            reporter.Accept(report, ack);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<HttpRequestException>(() => Post(h2))).StatusCode);
        gateway.Replicas.SetupGet(r => r.Deployments).Returns(new DeploymentsInformations([], new(1, [self]), []));
        foreach (var endpoint in new[] { h2, legacy, h2 })
        {
            gateway.Cluster.SetupGet(c => c.AuditTrail.Term).Returns(term);
            reporter.Reset();
            await Post(endpoint);
            await Post(endpoint);
            term++;
        }
        using var closed = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        closed.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int unavailable = ((IPEndPoint)closed.LocalEndPoint!).Port;
        var advertised = self with { Ports = failedFirst ? [3262, unavailable, legacy.Port] : [3262, legacy.Port, unavailable] };
        options.H2cPorts = [unavailable];
        var preferred = route.Resolve(advertised, options, "default")!;
        Assert.Equal(unavailable, preferred.Port);
        await Assert.ThrowsAsync<HttpRequestException>(() => Post(preferred));
        Assert.Equal(7, requests.Count);
        options.PrivatePort = unavailable;
        Assert.Equal(preferred, route.Resolve(advertised, options, "default"));
        options.PrivatePort = null;
        Assert.Equal(h2, route.Resolve(self, new SlimFaasOptions { H2cPorts = [h2.Port], BaseSlimDataUrl = options.BaseSlimDataUrl }, "default"));
        reporter.Reset();
        gateway.Cluster.SetupGet(c => c.AuditTrail.Term).Returns(term);
        var fallback = route.Resolve(advertised, options, "default")!;
        Assert.Equal(legacy, fallback);
        await Post(fallback);
        clock.Elapsed += 30 * clock.TimestampFrequency;
        Assert.Equal(preferred, route.Resolve(advertised, options, "default"));
        master.SetupGet(m => m.IsMaster).Returns(false);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Assert.ThrowsAsync<HttpRequestException>(() => Post(h2))).StatusCode);
        Assert.Equal(9, requests.Count);
        foreach (var group in requests.GroupBy(x => x.Port))
        {
            Assert.Single(group.Select(x => x.Connection).Distinct());
            Assert.All(group, r => Assert.Equal(r.Port == h2.Port ? "HTTP/2" : "HTTP/1.1", r.Protocol));
        }
    }

    private sealed class PausedDiscovery : IDisposable
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool?> Probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly SendClient Sender;
        internal int Sends;
        internal Stream? Body;
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? OnSend;
        private readonly HttpClient _client;

        internal PausedDiscovery()
        {
            var cache = new H2cProtocolCache(TimeProvider.System, (_, _, _) =>
            {
                Started.TrySetResult();
                return Probe.Task;
            });
            _client = new HttpClient(new H2cNegotiationHandler(cache, true)
            {
                InnerHandler = new HttpMessageHandlerStub((request, token) =>
                {
                    Interlocked.Increment(ref Sends);
                    if (OnSend is not null) return OnSend(request, token);
                    var response = new HttpResponseMessage(HttpStatusCode.OK);
                    if (Body is not null) response.Content = new StreamContent(Body) { Headers = { ContentType = new("text/event-stream") } };
                    return Task.FromResult(response);
                })
            });
            Sender = new SendClient(_client, NullLogger<SendClient>.Instance,
                Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions()), Mock.Of<INamespaceProvider>(), new());
        }

        public void Dispose()
        {
            Probe.TrySetResult(false);
            _client.Dispose();
        }
    }

    [Theory]
    [InlineData("replace", 200, 1)]
    [InlineData("expired", 503, 0)]
    [InlineData("policy", 503, 0)]
    [InlineData("transport", 503, 1)]
    [InlineData("cancelled", 499, 0)]
    public async Task Local_chat_can_change_target_only_before_transmission_within_the_original_budget(
        string scenario, int status, int sends)
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Local, clock: clock);
        using var discovery = new PausedDiscovery();
        using var cancellation = new CancellationTokenSource();
        await using var services = new ServiceCollection().AddSingleton(gateway.Service).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services, RequestAborted = cancellation.Token };
        context.Request.Method = "POST";
        using var body = new MemoryStream("message"u8.ToArray());
        context.Request.Body = body;
        context.Request.ContentLength = body.Length;
        string? target = null;
        string? received = null;
        TimeSpan? remaining = null;
        discovery.OnSend = async (request, token) =>
        {
            target = request.RequestUri!.Host;
            received = await request.Content!.ReadAsStringAsync(token);
            remaining = context.Features.Get<DispatchLease>()!.Deadline!.Value.Remaining;
            if (scenario == "transport") throw new DispatchInvalidatedException();
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        var call = SyncFunctionEndpoints.HandleSyncFunction("worker", "/v1/chat/completions", context,
            NullLogger<SyncFunction>.Instance, new(), discovery.Sender, gateway.Replicas.Object, Mock.Of<IJobService>(),
            Mock.Of<IWebSocketSendClient>(), Mock.Of<IWebSocketFunctionRepository>(), new());
        await discovery.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        clock.Elapsed += (scenario == "expired" ? 5 : 4) * clock.TimestampFrequency;
        if (scenario != "transport")
        {
            var replacement = Pod with { Uid = "B", Ip = "10.0.0.2", EndpointUrl = "http://10.0.0.2:80" };
            gateway.Function = gateway.Function with { Pods = [replacement] };
            gateway.State.Publish(new("worker", "B", 1, 2, gateway.State.Now, 5000, 1, true, false,
                gateway.Function.Admission!.Shared.Version));
        }
        if (scenario == "policy") gateway.Function = gateway.Function with { Admission = new AdmissionPolicy() };
        if (scenario == "cancelled") await cancellation.CancelAsync();
        discovery.Probe.SetResult(false);
        var result = await call.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(status, (result as IStatusCodeHttpResult)?.StatusCode ?? context.Response.StatusCode);
        Assert.Equal(sends, discovery.Sends);
        Assert.Equal(0, gateway.State.Demand("worker").Total);
        if (sends == 0) Assert.Equal(0, body.Position);
        else
        {
            Assert.Equal(scenario == "transport" ? Pod.Ip : "10.0.0.2", target);
            Assert.Equal("message", received);
            Assert.Equal(TimeSpan.FromSeconds(1), remaining);
        }
    }

    private sealed class OpenStream : MemoryStream
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource CloseStream = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            return CloseStream.Task.WaitAsync(cancellationToken);
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task Sync_route_rechecks_policy_after_discovery(bool cold, bool annotated, bool track)
    {
        var fixture = new Scaling.ScalingTestFixture();
        var gateway = new Gateway(AdmissionMode.Strict, shared: fixture.Admission);
        var strict = gateway.Function;
        var ready = strict with { Admission = annotated ? new AdmissionPolicy() : null };
        gateway.Function = cold ? ready with { Pods = [], EndpointReady = false } : ready;
        using var discovery = new PausedDiscovery();
        await using var services = new ServiceCollection().AddSingleton(gateway.Service).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = "POST";
        var call = SyncFunctionEndpoints.HandleSyncFunction("worker", "/work", context,
            NullLogger<SyncFunction>.Instance, new(), discovery.Sender, gateway.Replicas.Object, Mock.Of<IJobService>(),
            Mock.Of<IWebSocketSendClient>(), Mock.Of<IWebSocketFunctionRepository>(), new());
        gateway.Function = ready;
        await discovery.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (track)
        {
            gateway.Function = ready with { Replicas = 2, Admission = new() { Async = new(true) } };
            await fixture.SetFunctions(functions: [gateway.Function]);
            using var stream = new OpenStream();
            discovery.Body = stream;
            discovery.Probe.SetResult(false);
            try
            {
                await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(1, gateway.State.Demand("worker").Executing);
                await fixture.Replicas.CheckScaleAsync("default");
                fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r => r.Replicas < 2)), Times.Never);
            }
            finally { stream.CloseStream.TrySetResult(); }
            await call.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, gateway.State.Demand("worker").Executing);
            return;
        }
        gateway.Function = strict;
        var holder = await gateway.Enter();
        discovery.Probe.SetResult(false);
        var result = await call.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(503, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(0, discovery.Sends);
        Assert.Equal(holder.Reservation!.Id, Assert.Single(gateway.Budget.Slots).Id);
        await gateway.Service.FinishAsync("worker", holder, false);
    }

    [Fact]
    public async Task Cold_start_without_annotation_cannot_skip_a_new_strict_budget()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var holder = await gateway.Enter();
        var cold = gateway.Function with { Pods = [], EndpointReady = false, Admission = null };
        gateway.Function = cold;
        await using var services = new ServiceCollection().AddSingleton(gateway.Service).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var call = SyncFunctionEndpoints.HandleSyncFunction("worker", "/events", context,
            NullLogger<SyncFunction>.Instance, new(), gateway.Sender.Object, gateway.Replicas.Object, Mock.Of<IJobService>(),
            Mock.Of<IWebSocketSendClient>(), Mock.Of<IWebSocketFunctionRepository>(), new());
        Assert.False(call.IsCompleted);
        gateway.Function = cold with { Pods = [Pod], EndpointReady = true, Admission = new() { Sync = new(AdmissionMode.Strict) } };
        var result = await call.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(503, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        gateway.Sender.VerifyNoOtherCalls();
        Assert.Equal(holder.Reservation!.Id, Assert.Single(gateway.Budget.Slots).Id);
        await gateway.Service.FinishAsync("worker", holder, false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reused_address_during_cold_discovery_cannot_spend_the_replacement_claim(bool keepOriginal)
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var probe = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new H2cProtocolCache(TimeProvider.System, (_, _, _) => { started.SetResult(); return probe.Task; });
        int sends = 0;
        using var client = new HttpClient(new H2cNegotiationHandler(cache, useFunctionName: true)
        {
            InnerHandler = new HttpMessageHandlerStub((_, _) =>
            {
                sends++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })
        });
        var sender = new SendClient(client, NullLogger<SendClient>.Instance,
            Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions()), Mock.Of<INamespaceProvider>(), new());
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        var first = await gateway.Enter();
        context.Features.Set(first);
        var send = sender.SendHttpRequestSync(context, "worker", "/work", "", new(), first.BaseUrl);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var added = Pod with { Uid = "B", Ip = keepOriginal ? "10.0.0.2" : Pod.Ip, EndpointUrl = null };
        gateway.Function = gateway.Function with { Pods = keepOriginal ? [Pod, added] : [added] };
        gateway.State.Publish(new("worker", "B", 1, 2, gateway.State.Now, 5000, 1, true, false,
            gateway.Function.Admission!.Shared.Version));
        gateway.Apply(new() { Function = "worker", Term = 1, Revision = 2, Maximum = keepOriginal ? 2 : 1,
            Retired = keepOriginal ? [] : ["A"], Pods = gateway.Function.Pods.Select(p =>
                new PodBudget(p.Ip, p.Uid!, 1, true, true)).ToArray() });
        if (keepOriginal)
        {
            probe.SetResult(false);
            using var response = await send;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, sends);
            Assert.Equal(first.Reservation!.Id, Assert.Single(gateway.Budget.Slots).Id);
            await gateway.Service.FinishAsync("worker", first, false);
            return;
        }
        var second = await gateway.Enter();
        Assert.Equal("B", second.Uid);
        probe.SetResult(false);
        await Assert.ThrowsAsync<DispatchInvalidatedException>(() => send);
        Assert.False(first.TransportStarted);
        Assert.Equal(0, sends);
        await gateway.Service.FinishAsync("worker", first, first.TransportStarted);
        Assert.Equal(second.Reservation!.Id, Assert.Single(gateway.Budget.Slots).Id);
        await gateway.Service.FinishAsync("worker", second, false);
    }

    [Fact]
    public async Task Local_selection_cannot_skip_a_new_strict_budget()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var other = new Gateway(AdmissionMode.Strict);
        var holder = await other.Enter();
        gateway.Data.Replace(other.Data.Capture());
        var local = gateway.Function with { Admission = gateway.Function.Admission! with { Sync = new(AdmissionMode.Local, 0) } };
        gateway.Replicas.SetupSequence(r => r.Deployments)
            .Returns(new DeploymentsInformations([local], new(1, []), []))
            .Returns(new DeploymentsInformations([gateway.Function], new(1, []), []));
        Assert.Equal(429, (await gateway.Service.EnterAsync(local, CancellationToken.None)).Error);
        Assert.Equal(0, gateway.State.Demand("worker").Executing);
        Assert.Equal(holder.Reservation!.Id, Assert.Single(gateway.Budget.Slots).Id);
        await other.Service.FinishAsync("worker", holder, false);
    }

    [Theory]
    [InlineData(AdmissionMode.Local)]
    [InlineData(AdmissionMode.Default)]
    public async Task A_term_change_invalidates_metric_selection_and_handoff_before_retain(AdmissionMode mode)
    {
        var gateway = new Gateway(mode);
        gateway.Function = gateway.Function with { Admission = gateway.Function.Admission! with { Async = new(true) } };
        var lease = await gateway.Enter();
        Assert.NotNull(gateway.Service.AsyncAddress(gateway.Function, Pod.Ip));
        gateway.Cluster.SetupGet(c => c.AuditTrail.Term).Returns(2L);
        Assert.Null(gateway.Service.AsyncAddress(gateway.Function, Pod.Ip));
        Assert.Empty(await gateway.Service.DequeueAsync(gateway.Function, gateway.Queue.Object, [], 1));
        if (mode == AdmissionMode.Local)
        {
            Assert.Throws<DispatchInvalidatedException>(() => lease.Deadline!.Value.Check());
            await gateway.Service.FinishAsync("worker", lease, false);
            Assert.Equal(429, (await gateway.Enter()).Error);
        }
        else await gateway.Service.FinishAsync("worker", lease, false);
        gateway.Database.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Cancellation_during_discovery_releases_the_same_pod_without_an_application_send()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var probe = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new H2cProtocolCache(TimeProvider.System, (_, _, _) => { started.SetResult(); return probe.Task; });
        int sends = 0;
        using var client = new HttpClient(new H2cNegotiationHandler(cache, useFunctionName: true)
        {
            InnerHandler = new HttpMessageHandlerStub((_, _) =>
            {
                sends++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })
        });
        var sender = new SendClient(client, NullLogger<SendClient>.Instance,
            Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions()), Mock.Of<INamespaceProvider>(), new());
        using var cancelled = new CancellationTokenSource();
        var context = new DefaultHttpContext { RequestAborted = cancelled.Token };
        context.Request.Method = "GET";
        var first = await gateway.Enter();
        context.Features.Set(first);
        var call = sender.SendHttpRequestSync(context, "worker", "/work", "", new(), first.BaseUrl);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.False(first.TransportStarted);
        Assert.Equal(0, sends);
        await gateway.Service.FinishAsync("worker", first, first.TransportStarted);
        probe.SetResult(false);
        var second = await gateway.Enter();
        Assert.Equal(first.Uid, second.Uid);
        context.RequestAborted = CancellationToken.None;
        context.Features.Set(second);
        using var response = await sender.SendHttpRequestSync(context, "worker", "/work", "", new(), second.BaseUrl);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, sends);
        await gateway.Service.FinishAsync("worker", second, false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_rejected_protocol_frees_capacity_but_lost_responses_remain_charged(bool invalid)
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var message = Assert.Single(await gateway.ReserveAsync(offloaded: false));
        int sends = 0;
        using var client = new HttpClient(new HttpMessageHandlerStub((_, _) =>
        {
            sends++;
            throw new HttpRequestException("Response lost");
        }));
        var sender = new SendClient(client, NullLogger<SendClient>.Instance,
            Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions()), Mock.Of<INamespaceProvider>(), new());
        var config = new SlimFaasDefaultConfiguration
        {
            RequireDeliveryOutcome = true, Transport = new() { Protocol = invalid ? FunctionHttpProtocol.Http2 : FunctionHttpProtocol.Http11 }
        };
        var error = await Record.ExceptionAsync(() => sender.SendHttpRequestAsync(
            new([], [1], "worker", "/work", "POST", ""), config, Pod.EndpointUrl));
        var completion = new CompletedHttpRequest(null!, 500, error);
        Assert.Equal(invalid ? "Preparation" : "Transport", completion.Source);
        Assert.Equal(invalid ? 0 : 1, sends);
        Assert.True((await gateway.Service.CompleteAsync("worker", message.Id, 500, message.ProducerToken, completion.Source)).Applied);
        Assert.Equal(invalid ? 0 : 429, (await gateway.Enter()).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_offload_finishing_after_timeout_never_dispatches_even_after_a_sweep(bool sweep)
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        var messages = await gateway.ReserveAsync(managed: sweep);
        using var body = new MemoryStream([1]);
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-0", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                clock.Utc = clock.Utc.AddSeconds(3);
                if (sweep)
                    DeadLetterStateMachine.Apply(new() { Action = DeadLetterAction.Sweep, Function = "worker",
                        NowTicks = clock.Utc.Ticks }, gateway.Data);
                return new FilePullResult(body);
            });
        using var worker = gateway.Worker();
        await worker.DispatchReservedMessagesAsync([], messages, [], gateway.Function, CancellationToken.None);
        gateway.Sender.VerifyNoOtherCalls();
        Assert.False(body.CanRead);
        Assert.Empty(gateway.Budget.Slots);
        Assert.Empty(gateway.Budget.Contracts);
        if (sweep)
        {
            Assert.Empty(gateway.Data.Queues["Queue:worker"]);
            Assert.Single(gateway.Data.Hashsets[DeadLetterKeys.Messages("worker")]);
        }
        else
        {
            var next = Assert.Single(await gateway.Service.DequeueAsync(gateway.Function, gateway.Queue.Object, [], 1));
            Assert.Equal(0, next.TryNumber);
            Assert.True(gateway.Service.OwnsAttempt("worker", next));
            Assert.False(gateway.Service.OwnsAttempt("worker", messages[0]));
            await gateway.Service.ReturnUnsentAsync("worker", messages[0]);
            Assert.True(gateway.Service.OwnsAttempt("worker", next));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cold_discovery_cannot_extend_the_original_attempt_after_a_slow_pull(bool sweep)
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        var messages = await gateway.ReserveAsync(managed: sweep);
        using var body = new MemoryStream([1]);
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-0", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                clock.Utc = clock.Utc.AddMilliseconds(1600);
                return new FilePullResult(body);
            });
        int probes = 0, sends = 0;
        var cache = new H2cProtocolCache(clock, (_, _, _) =>
        {
            probes++;
            clock.Utc = clock.Utc.AddMilliseconds(600);
            if (sweep)
                DeadLetterStateMachine.Apply(new() { Action = DeadLetterAction.Sweep, Function = "worker",
                    NowTicks = clock.Utc.Ticks }, gateway.Data);
            return Task.FromResult<bool?>(false);
        });
        using var client = new HttpClient(new H2cNegotiationHandler(cache, true)
        {
            InnerHandler = new HttpMessageHandlerStub((_, _) =>
            {
                sends++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })
        });
        var sender = new SendClient(client, NullLogger<SendClient>.Instance,
            Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions()), Mock.Of<INamespaceProvider>(), new());
        using var worker = gateway.Worker(sender: sender);
        var active = new Dictionary<string, TrackedHttpRequest>();
        await worker.DispatchReservedMessagesAsync(active, messages, [], gateway.Function, CancellationToken.None);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(QueueDispatchState.Empty);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (active.Count > 0)
        {
            await Task.Delay(10, timeout.Token);
            await worker.DoOneCycleAsync([], new() { ["worker"] = active }, [], timeout.Token);
        }
        Assert.Equal(1, probes);
        Assert.Equal(0, sends);
        Assert.False(body.CanRead);
        Assert.Empty(gateway.Budget.Slots);
        Assert.Empty(gateway.Budget.Contracts);
        if (sweep) Assert.Single(gateway.Data.Hashsets[DeadLetterKeys.Messages("worker")]);
        else Assert.Equal(0, gateway.Data.Queue("Queue:worker").Find("job-0")!.NumberOfTries());
    }

    [Fact]
    public async Task Failed_slow_pull_keeps_the_inline_default_sibling_from_dispatching_after_a_sweep()
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Default, clock: clock);
        var messages = await gateway.ReserveAsync(2, managed: true, inlineLast: true);
        gateway.Function = gateway.Function with { Admission = null };
        gateway.Queue.Setup(q => q.ListCallbackAsync("worker", It.IsAny<ListQueueItemStatus>())).Returns(Task.CompletedTask);
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-0", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                clock.Utc = clock.Utc.AddSeconds(3);
                DeadLetterStateMachine.Apply(new() { Action = DeadLetterAction.Sweep, Function = "worker",
                    NowTicks = clock.Utc.Ticks }, gateway.Data);
                return new FilePullResult(null);
            });
        using var worker = gateway.Worker();
        await worker.DispatchReservedMessagesAsync([], messages, [], gateway.Function, CancellationToken.None);
        gateway.Sender.VerifyNoOtherCalls();
        Assert.Equal(2, gateway.Data.Hashsets[DeadLetterKeys.Messages("worker")].Count);
    }

    [Fact]
    public async Task Saturated_preparation_settles_failure_and_returns_the_unsent_sibling_at_try_zero()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var messages = await gateway.ReserveAsync(2, inlineLast: true);
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-0", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FilePullResult(null));
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.Response && m.Source == "Preparation")))
            .Returns((HttpAdmissionMutation command) =>
            {
                if (!allow.Task.IsCompleted) throw new BatchQueueFullException("full");
                var applied = gateway.Apply(command);
                recovered.TrySetResult();
                return Task.FromResult(applied);
            });
        using var worker = gateway.Worker();
        try
        {
            await worker.DispatchReservedMessagesAsync([], messages, [], gateway.Function, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            gateway.Sender.VerifyNoOtherCalls();
            Assert.Single(gateway.Budget.Slots);
            Assert.Equal(0, gateway.Data.Queue("Queue:worker").Find("job-1")!.NumberOfTries());
        }
        finally { allow.TrySetResult(); }
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(gateway.Budget.Slots);
        var sibling = Assert.Single(await gateway.Service.DequeueAsync(gateway.Function, gateway.Queue.Object, [], 2));
        Assert.Equal("job-1", sibling.Id);
        Assert.Equal(0, sibling.TryNumber);
    }

    [Theory]
    [InlineData(false, 0, false, false)]
    [InlineData(true, 0, false, false)]
    [InlineData(true, 0, true, false)]
    [InlineData(true, 500, false, false)]
    [InlineData(true, 504, false, false)]
    [InlineData(true, 504, true, false)]
    [InlineData(true, 0, false, true)]
    public async Task A_rejected_unsent_return_does_not_strand_the_batch_or_open_bodies(bool expire, int retryStatus, bool disableDlq, bool retire)
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        var original = gateway.Function;
        var messages = await gateway.ReserveAsync(2, managed: disableDlq, retry: retryStatus != 0, retryStatus: retryStatus);
        if (disableDlq)
            DeadLetterStateMachine.Apply(new()
            {
                Action = DeadLetterAction.Policy, Function = "worker", NowTicks = clock.Utc.Ticks,
                Policy = new() { Enabled = false, MaxAgeSeconds = 600, MaxLength = 100 }
            }, gateway.Data);
        using var first = new MemoryStream([1]);
        using var second = new MemoryStream([2]);
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-0", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FilePullResult(first));
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-1", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                gateway.Function = original with { Pods = [retire ? Pod with { Uid = "B" } : Pod with { Ready = false }] };
                return new FilePullResult(second);
            });
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.ReturnUnsent && m.Id == messages[0].Id)))
            .Returns((HttpAdmissionMutation command) =>
            {
                if (!allow.Task.IsCompleted) throw new BatchQueueFullException("full");
                var applied = gateway.Apply(command);
                recovered.TrySetResult();
                return Task.FromResult(applied);
            });
        using var worker = gateway.Worker();
        try
        {
            await worker.DispatchReservedMessagesAsync([], messages, [], original, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(first.CanRead);
            Assert.False(second.CanRead);
            Assert.Single(gateway.Budget.Slots);
            if (expire)
            {
                clock.Utc = clock.Utc.AddSeconds(3);
                if (retire)
                {
                    Assert.True(gateway.Apply(new()
                    {
                        Function = "worker", Term = 1, Revision = 3, Maximum = 2,
                        Pods = [new(Pod.Ip, "B", 2, true, true)], Retired = ["A"], ValidUntilTicks = clock.Utc.Ticks
                    }).Applied);
                    Assert.Empty(gateway.Budget.Slots);
                    gateway.State.Publish(new("worker", "B", 1, 3, gateway.State.Now, 5000, 2, true, false,
                        original.Admission!.Shared.Version));
                }
                await gateway.Service.ExpireCallbacksAsync("worker", _ => Assert.Fail("Deleted unsent body"));
                if (disableDlq)
                    DeadLetterStateMachine.Apply(new()
                    {
                        Action = DeadLetterAction.Sweep, Function = "worker", NowTicks = clock.Utc.Ticks
                    }, gateway.Data);
                var pop = new SlimDataBatchOperationResult();
                SlimDataInterpreter.Pop(new() { Key = "Queue:worker", TransactionId = "sweep", Count = 0,
                    NowTicks = clock.Utc.Ticks }, gateway.Data, pop);
                var held = gateway.Data.Queue("Queue:worker").Find(messages[0].Id)!;
                Assert.Equal(0, Assert.Single(held.RetryQueueElements).EndTimeStamp);
            }
            gateway.Sender.VerifyNoOtherCalls();
        }
        finally { allow.TrySetResult(); }
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(gateway.Budget.Slots);
        if (!retire) gateway.Function = original;
        var again = await gateway.Service.DequeueAsync(gateway.Function, gateway.Queue.Object, [], 2);
        if (retire) Assert.All(gateway.Budget.Slots, slot => Assert.Equal("B", slot.Incarnation));
        Assert.Equal(messages.Select(m => m.Id), again.Select(m => m.Id));
        Assert.All(again, m => Assert.Equal(0, m.TryNumber));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task Superseding_pop_resolves_the_held_retry_and_does_not_block_B(bool strict, bool demote, bool shutdown)
    {
        var clock = new ManualClock();
        var gateway = new Gateway(strict ? AdmissionMode.Strict : AdmissionMode.Default, clock: clock);
        int timeout = demote || shutdown ? 30 : 2;
        var original = Assert.Single(await gateway.ReserveAsync(managed: true, offloaded: false, retry: true, timeout: timeout));
        using var cancellation = new CancellationTokenSource();
        var owner = new TrackedHttpRequest(0, "worker", MemoryPackSerializer.Deserialize<CustomRequest>(original.Data),
            original.Id, 0, Pod.Ip, "activity", null, cancellation, new HashSet<int>(),
            original.ProducerToken, strict ? DispatchKind.Strict : DispatchKind.Ordinary);
        var active = new Dictionary<string, TrackedHttpRequest> { [owner.Id] = owner };
        if (strict) gateway.Function = gateway.Function with { Admission = new() { Sync = new(AdmissionMode.Local) } };
        await SlimDataInterpreter.DoListLeftPushBatchAsync(new()
        {
            Items = [new() { Key = "Queue:worker", Identifier = "B", NowTicks = clock.Utc.Ticks, Value = original.Data,
                RetryTimeout = 2, Retries = [], HttpStatusCodesWorthRetrying = [] }]
        }, gateway.Data);
        clock.Utc = clock.Utc.AddSeconds(timeout + 2);
        var result = new SlimDataBatchOperationResult();
        SlimDataInterpreter.Pop(new()
        {
            Key = "Queue:worker", Count = 1, TransactionId = "local", ReservedIps = [Pod.Ip], NowTicks = clock.Utc.Ticks
        }, gateway.Data, result);
        var retry = Assert.Single(result.QueueItems!);
        Assert.Equal(original.Id, retry.Id);
        Assert.Equal(1, retry.TryNumber);
        retry.ProducerToken = StreamPublication.Token("worker", retry.Id, retry.TryNumber, "local");
        using var worker = gateway.Worker(master: Mock.Of<IMasterService>(m => m.IsMaster == !demote));
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (demote)
        {
            gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
                m => m.Action == HttpAdmissionAction.ReturnUnsent))).Returns((HttpAdmissionMutation command) =>
            {
                if (!resume.Task.IsCompleted)
                {
                    rejected.TrySetResult();
                    throw new BatchQueueFullException("full");
                }
                var applied = gateway.Apply(command);
                accepted.TrySetResult();
                return Task.FromResult(applied);
            });
        }
        var originalSend = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observing = shutdown ? worker.ObserveCompletionAsync(originalSend.Task, owner) : Task.CompletedTask;
        await worker.DispatchReservedMessagesAsync(active, [retry], [], gateway.Function, CancellationToken.None);
        if (demote || shutdown)
        {
            if (shutdown)
            {
                gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(QueueDispatchState.Empty);
                await worker.StartAsync(CancellationToken.None);
                var stopping = worker.StopAsync(CancellationToken.None);
                Assert.Single(gateway.Data.Queue("Queue:worker").Find(original.Id)!.RetryQueueElements);
                originalSend.SetResult(new HttpResponseMessage(HttpStatusCode.OK));
                await observing;
                await stopping;
                gateway.Database.Verify(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
                    m => m.Action == HttpAdmissionAction.ReturnUnsent)), Times.Once);
            }
            else
            {
                await worker.DoOneCycleAsync([], new() { ["worker"] = active }, [], CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(1));
                Assert.True(cancellation.IsCancellationRequested);
                await rejected.Task.WaitAsync(TimeSpan.FromSeconds(1));
                await Task.Delay(TimeSpan.FromMilliseconds(2100));
                await worker.DoOneCycleAsync([], [], [], CancellationToken.None);
                resume.SetResult();
                await accepted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
            Assert.Single(gateway.Data.Queue("Queue:worker").Find(original.Id)!.RetryQueueElements);
            SlimDataInterpreter.Pop(new()
            {
                Key = "Queue:worker", Count = 1, TransactionId = "new-leader", ReservedIps = [Pod.Ip], NowTicks = clock.Utc.Ticks
            }, gateway.Data, result);
            var returned = Assert.Single(result.QueueItems!);
            Assert.Equal(original.Id, returned.Id);
            Assert.Equal(1, returned.TryNumber);
            gateway.Sender.VerifyNoOtherCalls();
            return;
        }
        if (strict)
        {
            Assert.Single(gateway.Data.Queue("Queue:worker").Find(original.Id)!.RetryQueueElements);
            await gateway.Service.CompleteAsync("worker", original.Id, 200, original.ProducerToken, "Http");
        }
        else
            await worker.ObserveCompletionAsync(Task.FromException<HttpResponseMessage>(
                new HttpPreparationException { Expired = true }), owner);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(new QueueDispatchState(1, 0, 0, []));
        gateway.Queue.Setup(q => q.DequeueAsync("worker", 1, It.IsAny<IList<string>>()))
            .ReturnsAsync([new("B", original.Data, 0, true, clock.Utc.Ticks, 2 * TimeSpan.TicksPerSecond, Pod.Ip)]);
        gateway.Sender.Setup(c => c.SendHttpRequestAsync(It.IsAny<CustomRequest>(), It.IsAny<SlimFaasDefaultConfiguration>(),
            It.IsAny<string?>(), It.IsAny<CancellationTokenSource?>(), It.IsAny<IProxy?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));
        var pending = new Dictionary<string, Dictionary<string, TrackedHttpRequest>>();
        await worker.DoOneCycleAsync([], pending, [], CancellationToken.None);
        Assert.Contains("B", pending["worker"].Keys);
        Assert.Single(gateway.Data.Queue("Queue:worker").Find(original.Id)!.RetryQueueElements);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_old_local_worker_cannot_acknowledge_a_strict_retry(bool managed)
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Local, clock: clock);
        var original = Assert.Single(await gateway.ReserveAsync(managed: managed, offloaded: false, retry: true));
        clock.Utc = clock.Utc.AddSeconds(4);
        gateway.Function = gateway.Function with { Admission = new() { Sync = new(AdmissionMode.Strict, 0) } };
        gateway.Apply(new() { Function = "worker", Term = 1, Revision = 1, Maximum = 1,
            Pods = [new(Pod.Ip, "A", 1, true, true)] });
        var retry = Assert.Single(await gateway.Service.DequeueAsync(gateway.Function, gateway.Queue.Object, [], 1));
        using var cancellation = new CancellationTokenSource();
        var owner = new TrackedHttpRequest(0, "worker", MemoryPackSerializer.Deserialize<CustomRequest>(original.Data),
            original.Id, 0, Pod.Ip, "activity", null, cancellation, new HashSet<int>(), DispatchToken: original.ProducerToken);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(QueueDispatchState.Empty);
        using var worker = gateway.Worker();
        await worker.ObserveCompletionAsync(Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)), owner);
        await worker.DoOneCycleAsync([], [], [], CancellationToken.None);
        await gateway.Service.FailPreparationAsync("worker", original.Id, 500, original.ProducerToken!, false);
        Assert.True(gateway.Service.OwnsAttempt("worker", retry));
        Assert.Equal(429, (await gateway.Enter()).Error);
        Assert.True((await gateway.Service.CompleteAsync("worker", retry.Id, 200, retry.ProducerToken, "Http")).Applied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_before_dispatch_returns_the_whole_batch_without_spending_an_attempt(bool duringPull)
    {
        using var stop = new CancellationTokenSource();
        var lifetime = Mock.Of<IHostApplicationLifetime>(x => x.ApplicationStopping == stop.Token);
        var gateway = new Gateway(AdmissionMode.Strict, lifetime: lifetime);
        var messages = await gateway.ReserveAsync(2, inlineLast: true);
        int submissions = 0;
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.ReturnUnsent))).Returns((HttpAdmissionMutation command) =>
        {
            Assert.True(lifetime.ApplicationStopping.IsCancellationRequested);
            if (Interlocked.Increment(ref submissions) == 1) throw new BatchQueueFullException("full");
            return Task.FromResult(gateway.Apply(command));
        });
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-0", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                stop.Cancel();
                throw new OperationCanceledException(stop.Token);
            });
        if (!duringPull) stop.Cancel();
        using var worker = gateway.Worker();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            worker.DispatchReservedMessagesAsync([], messages, [], gateway.Function, stop.Token));
        Assert.Equal(3, submissions);
        gateway.Sender.VerifyNoOtherCalls();
        Assert.Empty(gateway.Budget.Slots);
        var again = await gateway.Service.DequeueAsync(gateway.Function, gateway.Queue.Object, [], 2);
        Assert.Equal(2, again.Count);
        Assert.All(again, m => Assert.Equal(0, m.TryNumber));
    }

    [Theory]
    [InlineData(AdmissionMode.Local, false)]
    [InlineData(AdmissionMode.Local, true)]
    [InlineData(AdmissionMode.Default, false)]
    [InlineData(AdmissionMode.Default, true)]
    public async Task Demotion_never_acknowledges_ownership_cancellation_alongside_a_real_response(
        AdmissionMode mode, bool successFirst)
    {
        var gateway = new Gateway(mode);
        var messages = await gateway.ReserveAsync(2, offloaded: false, retry: true, retryStatus: 504);
        var pending = new Dictionary<string, TrackedHttpRequest>();
        var requests = new Dictionary<string, Dictionary<string, TrackedHttpRequest>> { ["worker"] = pending };
        using var worker = gateway.Worker(master: Mock.Of<IMasterService>(m => !m.IsMaster));
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        TrackedHttpRequest Track(QueueData item, CancellationTokenSource cancellation) =>
            pending[item.Id] = new(0, "worker", MemoryPackSerializer.Deserialize<CustomRequest>(item.Data),
                item.Id, 0, Pod.Ip, "activity", null, cancellation, new HashSet<int> { 504 }, item.ProducerToken);
        var cancelled = Track(messages[0], first);
        var success = Track(messages[1], second);
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmed = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observeCancellation = worker.ObserveCompletionAsync(held.Task, cancelled);
        var observeSuccess = worker.ObserveCompletionAsync(confirmed.Task, success);
        await worker.DoOneCycleAsync([], requests, [], CancellationToken.None);
        Assert.True(first.IsCancellationRequested);
        if (successFirst)
        {
            confirmed.SetResult(new(HttpStatusCode.OK));
            await observeSuccess;
        }
        held.SetCanceled(first.Token);
        await observeCancellation;
        if (!successFirst)
        {
            confirmed.SetResult(new(HttpStatusCode.OK));
            await observeSuccess;
        }
        await worker.DoOneCycleAsync([], requests, [], CancellationToken.None);
        gateway.Database.Verify(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.WorkerResponse && m.Id == cancelled.Id)), Times.Never);
        Assert.Equal(cancelled.Id, Assert.Single(gateway.Data.Queue("Queue:worker").Items).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ordinary_pop_is_returned_when_admission_becomes_mandatory_during_discovery(bool strict)
    {
        var gateway = new Gateway(AdmissionMode.Default);
        var original = gateway.Function;
        var messages = await gateway.ReserveAsync(offloaded: false, timeout: 30);
        int sends = 0, probes = 0;
        var cache = new H2cProtocolCache(TimeProvider.System, (_, _, _) =>
        {
            probes++;
            gateway.Function = original with { Admission = original.Admission! with
            {
                Sync = new(strict ? AdmissionMode.Strict : AdmissionMode.Default), Async = new(!strict)
            } };
            gateway.State.Publish(new("worker", "A", 1, 2, gateway.State.Now, 5000, 0, false, false,
                gateway.Function.Admission!.Shared.Version));
            return Task.FromResult<bool?>(false);
        });
        using var client = new HttpClient(new H2cNegotiationHandler(cache, true)
        {
            InnerHandler = new HttpMessageHandlerStub((_, _) =>
            {
                sends++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })
        });
        var sender = new SendClient(client, NullLogger<SendClient>.Instance,
            Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions()), Mock.Of<INamespaceProvider>(), new());
        using var worker = gateway.Worker(sender: sender);
        var active = new Dictionary<string, TrackedHttpRequest>();
        await worker.DispatchReservedMessagesAsync(active, messages, [], original, CancellationToken.None);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(new QueueDispatchState(1, 0, 0, []));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (active.Count > 0)
        {
            await Task.Delay(10, timeout.Token);
            await worker.DoOneCycleAsync([], new() { ["worker"] = active }, [], timeout.Token);
        }
        Assert.Equal(1, probes);
        Assert.Equal(0, sends);
        Assert.Empty(Assert.Single(gateway.Data.Queue("Queue:worker").Items).RetryQueueElements);
    }

    [Theory]
    [InlineData(AdmissionMode.Strict, false)]
    [InlineData(AdmissionMode.Strict, true)]
    [InlineData(AdmissionMode.Default, false)]
    public async Task Stop_during_snapshot_cannot_start_a_reservation(AdmissionMode mode, bool started)
    {
        var gateway = new Gateway(mode);
        var backend = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (started)
        {
            var item = Assert.Single(await gateway.ReserveAsync(timeout: 30, offloaded: false));
            await gateway.Service.ReturnUnsentAsync("worker", item);
            gateway.Database.Invocations.Clear();
            gateway.Sender.Setup(c => c.SendHttpRequestAsync(It.IsAny<CustomRequest>(), It.IsAny<SlimFaasDefaultConfiguration>(),
                It.IsAny<string?>(), It.IsAny<CancellationTokenSource?>(), It.IsAny<IProxy?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), It.IsAny<string?>()))
                .Returns(backend.Task);
        }
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<QueueDispatchState>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).Returns(() =>
        {
            if (started && gateway.Sender.Invocations.Count == 0) return Task.FromResult(new QueueDispatchState(1, 0, 0, []));
            paused.TrySetResult();
            return resume.Task;
        });
        using var worker = gateway.Worker();
        await worker.StartAsync(CancellationToken.None);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var stopped = worker.StopAsync(CancellationToken.None);
        if (started)
        {
            backend.SetResult(new(HttpStatusCode.OK));
            try
            {
                await stopped.WaitAsync(TimeSpan.FromSeconds(3));
                gateway.Database.Verify(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
                    m => m.Action == HttpAdmissionAction.Response && m.Status == 200)), Times.Once);
                Assert.Empty(gateway.Data.Queue("Queue:worker").Items);
            }
            finally { resume.TrySetResult(QueueDispatchState.Empty); }
            return;
        }
        resume.SetResult(new(1, 0, 0, []));
        await stopped.WaitAsync(TimeSpan.FromSeconds(4));
        gateway.Queue.Verify(q => q.GetDispatchStateAsync("worker"), Times.Once);
        gateway.Queue.VerifyNoOtherCalls();
        gateway.Database.VerifyNoOtherCalls();
        gateway.Sender.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, "timeout")]
    [InlineData(false, "orphan")]
    [InlineData(false, "error")]
    [InlineData(true, "error")]
    [InlineData(false, "transport")]
    [InlineData(true, "transport")]
    public async Task Legacy_callback_cannot_complete_a_retry_after_leaving_strict(bool managed, string exit)
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        var original = Assert.Single(await gateway.ReserveAsync(managed: managed, offloaded: exit == "orphan", retry: true));
        await using var services = new ServiceCollection().AddSingleton(gateway.Service).BuildServiceProvider();
        async Task<int?> Callback(string? token)
        {
            var context = new DefaultHttpContext { RequestServices = services };
            if (token is not null) context.Request.Headers["SlimFaas-Producer-Token"] = token;
            bool lostAcknowledgement = token is null && exit == "error";
            if (lostAcknowledgement) context.RequestAborted = new CancellationToken(canceled: true);
            var result = await AsyncFunctionEndpoints.HandleAsyncCallback("worker", original.Id,
                lostAcknowledgement ? "error" : "success", context,
                NullLogger<AsyncFunction>.Instance, gateway.Replicas.Object, Mock.Of<IJobService>(), gateway.Queue.Object);
            return Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;
        }
        Assert.True(gateway.Apply(new()
        {
            Action = HttpAdmissionAction.Response, Id = original.Id, Function = "worker",
            Status = exit == "transport" ? 500 : 202, Source = exit == "transport" ? "Transport" : "Http",
            ProofHash = StreamPublication.HashText(original.ProducerToken!)
        }).Applied);
        if (exit == "error") Assert.Equal(200, await Callback(null));
        gateway.Function = gateway.Function with { Admission = null };
        gateway.Apply(new() { Function = "worker", Term = 1, Revision = 2, Maximum = 0 });
        SlimDataBatchOperationResult Pop(string transaction)
        {
            clock.Utc = clock.Utc.AddSeconds(3);
            var outcome = new SlimDataBatchOperationResult();
            SlimDataInterpreter.Pop(new()
            {
                Key = "Queue:worker", NowTicks = clock.Utc.Ticks, Count = 1, TransactionId = transaction
            }, gateway.Data, outcome);
            return outcome;
        }
        if (exit is "timeout" or "orphan") Pop("timeout");
        var retry = Assert.Single(Pop("retry").QueueItems!);
        Assert.Equal(1, retry.TryNumber);
        string current = StreamPublication.Token("worker", retry.Id, retry.TryNumber, "retry");
        if (exit == "orphan")
        {
            var snapshot = gateway.Data.CapturePayload();
            gateway.Data.Replace(new SlimDataState(snapshot.Hashsets, snapshot.KeyValues, snapshot.Queues).Capture());
            clock.Utc = clock.Utc.AddSeconds(4);
            var cleanup = new List<string>();
            await gateway.Service.ExpireCallbacksAsync("worker", cleanup.Add);
            Assert.Equal("file-0", Assert.Single(cleanup));
            Assert.Empty(gateway.Data.Queue("Queue:worker").Items);
            Assert.Null(HttpAdmissionStore.Read(gateway.Data.CapturePayload(), "worker"));
            return;
        }
        Assert.Equal(409, await Callback(null));
        Assert.Equal(409, await Callback(original.ProducerToken));
        Assert.True(gateway.Apply(new()
        {
            Action = HttpAdmissionAction.WorkerResponse, Id = retry.Id, Function = "worker", Status = 202,
            ProofHash = StreamPublication.HashText(current)
        }).Applied);
        Assert.Equal(409, await Callback(null));
        Assert.Equal(409, await Callback(original.ProducerToken));
        Assert.Equal(200, await Callback(current));
        Assert.Empty(gateway.Data.Queue("Queue:worker").Items);
    }

    [Fact]
    public async Task Deferred_work_blocks_an_ordinary_pop_after_disabling_strict()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var first = Assert.Single(await gateway.ReserveAsync(offloaded: false, timeout: 30));
        Assert.True((await gateway.Service.CompleteAsync("worker", first.Id, 202, first.ProducerToken, "Http")).Applied);
        gateway.Apply(new() { Function = "worker", Term = 1, Revision = 2, Maximum = 0 });
        gateway.Function = gateway.Function with
        {
            Pods = [Pod, Pod with { Uid = "B", Ip = "10.0.0.2" }], NumberParallelRequest = 1,
            NumberParallelRequestPerPod = 1, Admission = new() { Sync = new(AdmissionMode.Local) }
        };
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker"))
            .ReturnsAsync(new QueueDispatchState(1, 1, 0, [new(first.Id, Pod.Ip)]));
        using var worker = gateway.Worker();
        await worker.DoOneCycleAsync([], [], [], CancellationToken.None);
        gateway.Queue.Verify(q => q.DequeueAsync("worker", It.IsAny<int>(), It.IsAny<IList<string>>()), Times.Never);
        Assert.True((await gateway.Service.CompleteAsync("worker", first.Id, 200, first.ProducerToken, "Callback")).Applied);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(new QueueDispatchState(1, 0, 0, []));
        gateway.Queue.Setup(q => q.DequeueAsync("worker", 1, It.IsAny<IList<string>>())).ReturnsAsync([]);
        await worker.DoOneCycleAsync([], [], [], CancellationToken.None);
        gateway.Queue.Verify(q => q.DequeueAsync("worker", 1, It.IsAny<IList<string>>()), Times.Once);
    }

    [Fact]
    public async Task Ordinary_body_pull_cannot_move_a_reservation_onto_a_full_pod()
    {
        var gateway = new Gateway(AdmissionMode.Default);
        var second = Pod with { Name = "worker-2", Uid = "B", Ip = "10.0.0.2", EndpointUrl = "http://10.0.0.2:80" };
        gateway.Function = gateway.Function with
        {
            Pods = [Pod, second], Replicas = 2, NumberParallelRequest = 2, NumberParallelRequestPerPod = 1
        };
        var job = Assert.Single(await gateway.ReserveAsync(timeout: 30));
        await SlimDataInterpreter.DoListLeftPushBatchAsync(new()
        {
            Items = [new() { Key = "Queue:worker", Identifier = "held", NowTicks = DateTime.UtcNow.Ticks,
                Value = job.Data, RetryTimeout = 30, Retries = [], HttpStatusCodesWorthRetrying = [] }]
        }, gateway.Data);
        SlimDataInterpreter.Pop(new()
        {
            Key = "Queue:worker", Count = 1, TransactionId = "other", ReservedIps = [second.Ip], NowTicks = DateTime.UtcNow.Ticks
        }, gateway.Data, new SlimDataBatchOperationResult());
        Assert.True((await gateway.Service.CompleteAsync("worker", "held", 202,
            StreamPublication.Token("worker", "held", 0, "other"), "Http", worker: true)).Applied);
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-0", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                gateway.Function = gateway.Function with { Pods = [second] };
                return new FilePullResult(new MemoryStream());
            });
        using var discovery = new PausedDiscovery();
        discovery.Probe.SetResult(false);
        using var worker = gateway.Worker(sender: discovery.Sender);
        await worker.DispatchReservedMessagesAsync([], [job], [], gateway.Function, CancellationToken.None);
        Assert.Equal(0, discovery.Sends);
        Assert.Empty(gateway.Data.Queue("Queue:worker").Find(job.Id)!.RetryQueueElements);
        Assert.Equal(1, gateway.Data.Queue("Queue:worker").Running(DateTime.UtcNow.Ticks, second.Ip));
    }

    [Fact]
    public async Task Global_saturation_ends_when_the_last_slot_is_released()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var lease = await gateway.Enter();
        int Count() => HttpAdmission.Candidates(gateway.Data.CapturePayload(), "worker", gateway.Budget,
            gateway.State.Clock.GetUtcNow().Ticks, false, out _).Count;
        Assert.Equal(0, Count());
        await gateway.Service.FinishAsync("worker", lease, false);
        Assert.Empty(gateway.Budget.Grants);
        Assert.Equal(1, Count());
    }

    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    public async Task Global_refusal_ends_the_pass_even_when_every_pod_was_free(int count)
    {
        var gateway = new Gateway(AdmissionMode.Local);
        var pods = Enumerable.Range(1, count).Select(i => Pod with { Uid = $"p{i}", Ip = $"10.0.0.{i}" }).ToArray();
        gateway.Function = gateway.Function with
        {
            Pods = pods, NumberParallelRequest = 1, NumberParallelRequestPerPod = 1,
            Admission = gateway.Function.Admission! with { Async = new(true), Shared = new() }
        };
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.IsAny<HttpAdmissionMutation>()))
            .ReturnsAsync((HttpAdmissionMutation command) =>
            {
                gateway.Data.Hashsets = gateway.Data.Hashsets.SetItem("\0stream:active-attempts",
                    ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty.Add("stream", MemoryPackSerializer.Serialize(
                        new DurableStreamDelivery { ElementId = "stream", Function = "worker", Replica = "other" })));
                return gateway.Apply(command);
            });
        Assert.Empty(await gateway.Service.DequeueAsync(gateway.Function, gateway.Queue.Object, [], 1));
        Assert.Single(gateway.Database.Invocations);
        Assert.Empty(await gateway.Service.DequeueAsync(gateway.Function, gateway.Queue.Object, [], 1));
        Assert.Single(gateway.Database.Invocations);
    }

    [Fact]
    public async Task Filtered_dispatch_uses_B_while_A_still_has_a_strict_stream()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var holder = await gateway.Enter();
        var second = Pod with { Name = "worker-2", Uid = "B", Ip = "10.0.0.2", EndpointUrl = "http://10.0.0.2:80" };
        gateway.Function = gateway.Function with
        {
            Pods = [Pod, second], Replicas = 2, NumberParallelRequest = 2, NumberParallelRequestPerPod = 1,
            Admission = gateway.Function.Admission! with { Sync = new(AdmissionMode.Local), Async = new(true) }
        };
        Assert.True(gateway.Apply(new() { Function = "worker", Term = 1, Revision = 2, Maximum = 0 }).Applied);
        gateway.State.Publish(new("worker", "B", 1, 2, gateway.State.Now, 5000, 1, true, false,
            gateway.Function.Admission!.Shared.Version));
        var job = Assert.Single(await gateway.ReserveAsync(offloaded: false, timeout: 30));
        await gateway.Service.ReturnUnsentAsync("worker", job);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(new QueueDispatchState(1, 0, 0, []));
        gateway.Sender.Setup(c => c.SendHttpRequestAsync(It.IsAny<CustomRequest>(), It.IsAny<SlimFaasDefaultConfiguration>(),
            It.IsAny<string?>(), It.IsAny<CancellationTokenSource?>(), It.IsAny<IProxy?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));
        using var worker = gateway.Worker();
        await worker.DoOneCycleAsync([], [], [], CancellationToken.None);
        var call = Assert.Single(gateway.Sender.Invocations);
        Assert.Equal(second.EndpointUrl, call.Arguments[2]);
        Assert.Equal(Proxy.RoutingTarget(second), call.Arguments[5]);
        Assert.Equal(holder.Reservation!.Id, Assert.Single(gateway.Budget.Slots).Id);
        await gateway.Service.FinishAsync("worker", holder, false);
    }

    [Fact]
    public async Task Queue_reservation_prevents_scale_down_while_the_next_function_is_blocked()
    {
        var fixture = new Scaling.ScalingTestFixture();
        var gateway = new Gateway(AdmissionMode.Strict, shared: fixture.Admission);
        var second = Pod with { Name = "worker-2", Uid = "B", Ip = "10.0.0.2", EndpointUrl = "http://10.0.0.2:80" };
        gateway.Function = gateway.Function with { Pods = [Pod, second], Replicas = 2, NumberParallelRequestPerPod = 10 };
        var job = Assert.Single(await gateway.ReserveAsync(offloaded: false, timeout: 30));
        await gateway.Service.ReturnUnsentAsync("worker", job);
        var slow = new DeploymentInformation("slow", "local", [], new(), 1);
        await fixture.SetFunctions(functions: [gateway.Function, slow]);
        gateway.Replicas.SetupGet(r => r.Deployments).Returns(fixture.Replicas.Deployments);
        Assert.False(fixture.Admission.CapturePeers(fixture.Replicas.Deployments).Incomplete);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(new QueueDispatchState(1, 0, 0, []));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<QueueDispatchState>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("slow")).Returns(() =>
        {
            waiting.TrySetResult();
            return resume.Task;
        });
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Sender.Setup(c => c.SendHttpRequestAsync(It.IsAny<CustomRequest>(), It.IsAny<SlimFaasDefaultConfiguration>(),
            It.IsAny<string?>(), It.IsAny<CancellationTokenSource?>(), It.IsAny<IProxy?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(() =>
            {
                sent.TrySetResult();
                return response.Task;
            });
        var signal = new SlimDataQueueSignal();
        using var worker = gateway.Worker(signal);
        Dictionary<string, Dictionary<string, TrackedHttpRequest>> active = [];
        var cycle = worker.DoOneCycleAsync([], active, [], CancellationToken.None);
        try
        {
            await Task.WhenAll(waiting.Task, sent.Task).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new HttpDemand(0, 1), fixture.Admission.Demand("worker"));
            var elected = new Scaling.ScalingTestFixture();
            elected.Admission.ReadQueues = gateway.Data.CapturePayload;
            await elected.SetFunctions(functions: [gateway.Function]);
            elected.Admission.Exchange(new AdmissionReport("former", [], 1, 0, 1, 1, elected.Admission.Now, true), 1);
            Assert.False(elected.Admission.CapturePeers(elected.Replicas.Deployments).Incomplete);
            Assert.Equal(new HttpDemand(0, 1), elected.Admission.Demand("worker"));
            await elected.Replicas.CheckScaleAsync("default");
            elected.Kubernetes.Verify(k => k.ScaleAsync(It.IsAny<ReplicaRequest>()), Times.Never);
            await fixture.Replicas.CheckScaleAsync("default");
            fixture.Kubernetes.Verify(k => k.ScaleAsync(It.Is<ReplicaRequest>(r =>
                r.Deployment == "worker" && r.Replicas < 2)), Times.Never);
        }
        finally
        {
            response.TrySetResult(new HttpResponseMessage(HttpStatusCode.OK));
            resume.TrySetResult(QueueDispatchState.Empty);
            await cycle;
        }
        await signal.WaitForChangeAsync(0, TimeSpan.FromSeconds(3), CancellationToken.None);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(QueueDispatchState.Empty);
        await worker.DoOneCycleAsync([], active, [], CancellationToken.None);
        Assert.Equal(0, fixture.Admission.Demand("worker").Executing);
        Assert.Empty(gateway.Data.Queue("Queue:worker").Items);
    }

    [Fact]
    public async Task An_election_fences_a_filtered_snapshot_and_commit_rechecks_both_limits()
    {
        var gateway = new Gateway(AdmissionMode.Default);
        gateway.Function = gateway.Function with
        {
            NumberParallelRequest = 1, NumberParallelRequestPerPod = 1,
            Admission = gateway.Function.Admission! with { Async = new(true) }
        };
        foreach (var item in await gateway.ReserveAsync(2, offloaded: false, timeout: 30))
            await gateway.Service.ReturnUnsentAsync("worker", item);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).Returns(async () =>
        {
            if (++reads == 1)
            {
                paused.SetResult();
                await resume.Task;
            }
            return new QueueDispatchState(2, 0, 0, []);
        });
        int sends = 0;
        gateway.Sender.Setup(c => c.SendHttpRequestAsync(It.IsAny<CustomRequest>(), It.IsAny<SlimFaasDefaultConfiguration>(),
            It.IsAny<string?>(), It.IsAny<CancellationTokenSource?>(), It.IsAny<IProxy?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(() =>
            {
                sends++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            });
        using var first = gateway.Worker();
        using var second = gateway.Worker();
        var delayed = first.DoOneCycleAsync([], [], [], CancellationToken.None);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(3));
        gateway.Cluster.SetupGet(c => c.AuditTrail.Term).Returns(2L);
        gateway.State.Publish(new("worker", "A", 2, 1, gateway.State.Now, 5000, 1, true, false,
            gateway.Function.Admission!.Shared.Version));
        await second.DoOneCycleAsync([], [], [], CancellationToken.None);
        resume.SetResult();
        await delayed;
        Assert.Equal(1, sends);
        gateway.Database.Verify(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.DequeueFiltered && m.Term == 2 && m.Maximum == 1)), Times.Once);
        foreach (bool sameTarget in new[] { true, false })
        {
            var rejected = gateway.Apply(new()
            {
                Action = HttpAdmissionAction.DequeueFiltered, Id = "late", Function = "worker",
                Term = 2, Maximum = sameTarget ? 2 : 1, Pods = [new(sameTarget ? Pod.Ip : "other", "A", 1, false, true)]
            });
            Assert.False(rejected.Applied);
        }
        Assert.Single(gateway.Data.Queue("Queue:worker").Active);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Discovery_cannot_dispatch_after_host_stop_or_an_ordinary_leadership_change(bool stop, bool demote)
    {
        var gateway = new Gateway(stop ? AdmissionMode.Strict : AdmissionMode.Default);
        var messages = await gateway.ReserveAsync(offloaded: false, timeout: 30);
        if (stop) await gateway.Service.ReturnUnsentAsync("worker", messages[0]);
        else gateway.Queue.Setup(q => q.DequeueAsync("worker", 1, It.IsAny<IList<string>>())).ReturnsAsync(messages);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(new QueueDispatchState(1, 0, 0, []));
        gateway.Database.Invocations.Clear();
        using var discovery = new PausedDiscovery();
        var master = new Mock<IMasterService>();
        master.SetupGet(m => m.IsMaster).Returns(true);
        using var worker = gateway.Worker(sender: discovery.Sender, master: master.Object);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Dictionary<string, Dictionary<string, TrackedHttpRequest>> active = [];
        if (stop) await worker.StartAsync(CancellationToken.None);
        else await worker.DoOneCycleAsync([], active, [], timeout.Token);
        await discovery.Started.Task.WaitAsync(timeout.Token);
        if (stop)
        {
            await worker.StopAsync(timeout.Token);
            Assert.Empty(gateway.Budget.Slots);
            Assert.Empty(gateway.Budget.Contracts);
            discovery.Probe.SetResult(false);
        }
        else
        {
            gateway.Cluster.SetupGet(c => c.AuditTrail.Term).Returns(2L);
            gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(QueueDispatchState.Empty);
            if (demote)
            {
                master.SetupGet(m => m.IsMaster).Returns(false);
                await worker.DoOneCycleAsync([], active, [], timeout.Token);
            }
            discovery.Probe.SetResult(false);
            while (gateway.Data.Queue("Queue:worker").Items.Single().RetryQueueElements.Length > 0)
            {
                await Task.Delay(10, timeout.Token);
                await worker.DoOneCycleAsync([], active, [], timeout.Token);
            }
        }
        Assert.Equal(0, discovery.Sends);
        Assert.Empty(Assert.Single(gateway.Data.Queue("Queue:worker").Items).RetryQueueElements);
        gateway.Database.Verify(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.ReturnUnsent && m.ProofHash != null)), Times.Once);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Invalid_batch_returns_before_disposing_the_first_body(bool fail, bool unready)
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var messages = await gateway.ReserveAsync(2, managed: unready, inlineLast: true, timeout: unready ? 1 : 30);
        using var body = new GatedBody(fail);
        if (fail) body.Resume.SetResult();
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-0", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (unready) gateway.Function = gateway.Function with { EndpointReady = false };
                else gateway.Cluster.SetupGet(c => c.AuditTrail.Term).Returns(2L);
                return new FilePullResult(body);
            });
        using var worker = gateway.Worker();
        var cycle = worker.DispatchReservedMessagesAsync([], messages, [], gateway.Function,
            CancellationToken.None, gateway.Service.CaptureLeadership());
        try
        {
            await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Empty(gateway.Budget.Slots);
            Assert.Empty(gateway.Budget.Contracts);
            Assert.Equal(2, gateway.Data.Queue("Queue:worker").Count);
            Assert.All(gateway.Data.Queue("Queue:worker").Items, item => Assert.Empty(item.RetryQueueElements));
        }
        finally { body.Resume.TrySetResult(); }
        await cycle.WaitAsync(TimeSpan.FromSeconds(3));
        gateway.Sender.VerifyNoOtherCalls();
    }

    private sealed class GatedBody(bool fail) : MemoryStream
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask DisposeAsync()
        {
            Started.TrySetResult();
            await Resume.Task;
            await base.DisposeAsync();
            Disposed.TrySetResult();
            if (fail) throw new IOException("Disposal failed");
        }
    }

    [Theory]
    [InlineData(1, 1, true, false)]
    [InlineData(1, 1, true, true)]
    [InlineData(1, 1, false, false)]
    [InlineData(2, 1, false, false)]
    [InlineData(2, 2, false, false)]
    public async Task Host_stop_during_strict_send_commits_the_observed_success_without_another_cycle(
        int count, int stopAt, bool gated, bool fail)
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        using var body = new GatedBody(fail);
        if (gated)
            gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-0", "sha", null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FilePullResult(body));
        foreach (var original in await gateway.ReserveAsync(count, offloaded: gated))
            await gateway.Service.ReturnUnsentAsync("worker", original);
        int submissions = 0, sends = 0;
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.Response))).Returns((HttpAdmissionMutation command) =>
        {
            if (Interlocked.Increment(ref submissions) == 1) throw new BatchQueueFullException("full");
            return Task.FromResult(gateway.Apply(command));
        });
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(new QueueDispatchState(count, 0, 0, []));
        var signal = new SlimDataQueueSignal();
        using var worker = gateway.Worker(signal);
        var stopped = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Sender.Setup(c => c.SendHttpRequestAsync(It.IsAny<CustomRequest>(), It.IsAny<SlimFaasDefaultConfiguration>(),
            It.IsAny<string?>(), It.IsAny<CancellationTokenSource?>(), It.IsAny<IProxy?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(() =>
            {
                if (++sends == stopAt) stopped.TrySetResult(worker.StopAsync(CancellationToken.None));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });
        await worker.StartAsync(CancellationToken.None);
        signal.Pulse();
        try { await stopped.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { body.Resume.TrySetResult(); }
        if (gated) await body.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(stopAt, sends);
        Assert.Equal(stopAt + 1, submissions);
        if (stopAt == count) Assert.Empty(gateway.Data.Queue("Queue:worker").Items);
        else
        {
            var suffix = Assert.Single(gateway.Data.Queue("Queue:worker").Items);
            Assert.Equal("job-1", suffix.Id);
            Assert.Empty(suffix.RetryQueueElements);
        }
        Assert.Empty(gateway.Budget.Slots);
        Assert.Empty(gateway.Budget.Contracts);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task Shutdown_drains_known_success_independently_of_suffix_returns_and_disposal(bool saturated, bool fail, bool deferred)
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        int count = saturated ? 2 : 3;
        foreach (var item in await gateway.ReserveAsync(count, offloaded: !saturated, inlineLast: true, timeout: 30))
            await gateway.Service.ReturnUnsentAsync("worker", item);
        using var body = new GatedBody(fail);
        if (fail && !deferred) body.Resume.SetResult();
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-0", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new FilePullResult(new MemoryStream([1])));
        gateway.Files.Setup(f => f.PullFileIfMissingAsync("file-1", "sha", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FilePullResult(body));
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(new QueueDispatchState(count, 0, 0, []));
        var success = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int responses = 0, returns = 0, sends = 0;
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.Response))).ReturnsAsync((HttpAdmissionMutation command) =>
        {
            Interlocked.Increment(ref responses);
            var result = gateway.Apply(command);
            if (result.Applied) success.TrySetResult();
            return result;
        });
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.ReturnUnsent))).ReturnsAsync((HttpAdmissionMutation command) =>
        {
            Interlocked.Increment(ref returns);
            if (saturated) throw new BatchQueueFullException("full");
            return gateway.Apply(command);
        });
        using var worker = gateway.Worker();
        var stopped = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Sender.Setup(c => c.SendHttpRequestAsync(It.IsAny<CustomRequest>(), It.IsAny<SlimFaasDefaultConfiguration>(),
            It.IsAny<string?>(), It.IsAny<CancellationTokenSource?>(), It.IsAny<IProxy?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(() =>
            {
                sends++;
                stopped.TrySetResult(worker.StopAsync(CancellationToken.None));
                return deferred ? response.Task : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });
        await worker.StartAsync(CancellationToken.None);
        try
        {
            if (deferred)
            {
                await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                response.SetResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            await success.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (deferred && fail) body.Resume.SetResult();
            await stopped.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(4));
        }
        finally { body.Resume.TrySetResult(); }
        Assert.Equal(1, sends);
        Assert.Equal(1, responses);
        Assert.True(returns >= 2);
        Assert.Null(gateway.Data.Queue("Queue:worker").Find("job-0"));
        if (!saturated)
        {
            await body.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(2, gateway.Data.Queue("Queue:worker").Count);
            Assert.All(gateway.Data.Queue("Queue:worker").Items, item => Assert.Empty(item.RetryQueueElements));
            Assert.Empty(gateway.Budget.Slots);
        }
    }

    [Fact]
    public async Task Queue_drain_yields_to_dispatch_when_more_responses_arrive_during_persistence()
    {
        var gateway = new Gateway(AdmissionMode.Default);
        gateway.Replicas.SetupGet(r => r.Deployments).Returns(new DeploymentsInformations([], new(1, []), []));
        using var worker = gateway.Worker();
        var commit = new TaskCompletionSource<SlimDataBatchOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitted = new List<string>();
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.IsAny<HttpAdmissionMutation>()))
            .Returns((HttpAdmissionMutation command) =>
            {
                submitted.Add(command.Id);
                return commit.Task;
            });
        Dictionary<string, Dictionary<string, TrackedHttpRequest>> active = new() { ["worker"] = [] };
        async Task CompleteAsync(string id)
        {
            var request = new TrackedHttpRequest(0, "worker", new CustomRequest(), id, 0, Pod.Ip,
                "activity", null, new CancellationTokenSource(), new HashSet<int>(), "proof", DispatchKind.Ordinary);
            active["worker"].Add(id, request);
            await worker.ObserveCompletionAsync(Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)), request);
        }

        await CompleteAsync("first");
        await CompleteAsync("second");
        var pass = worker.DoOneCycleAsync([], active, [], CancellationToken.None);
        Assert.Equal(["first", "second"], submitted);
        await CompleteAsync("late");
        commit.SetResult(new() { Applied = true });
        await pass.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(["first", "second"], submitted);
        Assert.Equal("late", Assert.Single(active["worker"]).Key);

        await worker.DoOneCycleAsync([], active, [], CancellationToken.None);
        Assert.Equal(["first", "second", "late"], submitted);
        Assert.Empty(active["worker"]);
    }

    [Fact]
    public async Task Stop_bounds_an_already_submitted_response_without_resubmitting()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var item = Assert.Single(await gateway.ReserveAsync(offloaded: false, timeout: 30));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<SlimDataBatchOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int submissions = 0;
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.Response))).Returns(() =>
        {
            Interlocked.Increment(ref submissions);
            entered.TrySetResult();
            return result.Task;
        });
        using var worker = gateway.Worker();
        using var cancellation = new CancellationTokenSource();
        var owner = new TrackedHttpRequest(0, "worker", MemoryPackSerializer.Deserialize<CustomRequest>(item.Data),
            item.Id, 0, Pod.Ip, "activity", null, cancellation, new HashSet<int>(), item.ProducerToken, DispatchKind.Strict);
        await worker.ObserveCompletionAsync(Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)), owner);
        await worker.StartAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1, submissions);
            Assert.Single(gateway.Budget.Slots);
        }
        finally { result.TrySetResult(new()); }
    }

    [Fact]
    public async Task Managed_sweep_retires_the_idle_202_contract_and_preserves_the_dead_letter_and_uncertain_slot()
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        var message = Assert.Single(await gateway.ReserveAsync(managed: true));
        Assert.True((await gateway.Service.CompleteAsync("worker", message.Id, 202, message.ProducerToken, "Http")).Applied);
        Assert.Single(gateway.Budget.Contracts);
        clock.Utc = clock.Utc.AddSeconds(3);
        await gateway.Service.FinishAsync("worker", await gateway.Enter(), true);
        DeadLetterStateMachine.Apply(new() { Action = DeadLetterAction.Sweep, Function = "worker",
            NowTicks = clock.Utc.Ticks }, gateway.Data);
        Assert.Empty(gateway.Budget.Contracts);
        Assert.True(Assert.Single(gateway.Budget.Slots).Uncertain);
        Assert.Empty(gateway.Data.Queues["Queue:worker"]);
        var value = Assert.Single(gateway.Data.Hashsets[DeadLetterKeys.Payloads("worker")]).Value;
        Assert.Equal("file-0", MemoryPackSerializer.Deserialize<CustomRequest>(value.Span).OffloadedFileId);
    }

    [Fact]
    public async Task Expired_pending_attempt_does_not_propose_empty_dequeues_or_hide_a_ready_sibling()
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        var held = Assert.Single(await gateway.ReserveAsync(offloaded: false, retry: true));
        gateway.Apply(new() { Function = "worker", Term = 1, Revision = 2, Maximum = 2, Pods = [new(Pod.Ip, "A", 2, true, true)] });
        gateway.State.Publish(new("worker", "A", 1, 2, gateway.State.Now, 5000, 2, true, false,
            gateway.Function.Admission!.Shared.Version));
        clock.Utc = clock.Utc.AddSeconds(4);
        QueueDispatchState Read() => SlimDataService.BuildQueueDispatchState(gateway.Data.CapturePayload(), "Queue:worker", clock.Utc.Ticks);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(Read);
        gateway.Database.Invocations.Clear();
        using var worker = gateway.Worker();
        Assert.Equal(0, Read().TotalPending);
        for (int i = 0; i < 4; i++) await worker.DoOneCycleAsync([], [], [], CancellationToken.None);
        gateway.Database.Verify(d => d.ExecuteHttpAdmissionAsync(It.IsAny<HttpAdmissionMutation>()), Times.Never);
        Assert.Equal(0, gateway.State.Demand("worker").Total);
        await SlimDataInterpreter.DoListLeftPushBatchAsync(new()
        {
            Items = [new() { Key = "Queue:worker", Identifier = "sibling", NowTicks = clock.Utc.Ticks, Value = held.Data,
                RetryTimeout = 2, Retries = [], HttpStatusCodesWorthRetrying = [] }]
        }, gateway.Data);
        Assert.Equal(1, Read().Available);
        var sibling = Assert.Single(await gateway.Service.DequeueAsync(gateway.Function, gateway.Queue.Object, [], 1));
        Assert.Equal("sibling", sibling.Id);
        await gateway.Service.ReturnUnsentAsync("worker", held);
        Assert.Equal(1, Read().Available);
    }

    [Fact]
    public async Task Protected_deadlines_do_not_starve_a_terminal_callback_at_the_end_of_the_index()
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        gateway.Function = gateway.Function with { NumberParallelRequestPerPod = 65, NumberParallelRequest = 65 };
        var batch = await gateway.ReserveAsync(65);
        var last = batch[^1];
        await gateway.Service.CompleteAsync("worker", last.Id, 202, last.ProducerToken, "Http");
        clock.Utc = clock.Utc.AddSeconds(3);
        List<string> deleted = [];
        for (int i = 0; i < 2; i++)
            await gateway.Service.ExpireCallbacksAsync("worker", deleted.Add);
        Assert.Empty(deleted);
        await gateway.Service.ExpireCallbacksAsync("worker", deleted.Add);
        Assert.Equal(["file-64"], deleted);
        Assert.Equal(64, gateway.Data.Queue("Queue:worker").Count);
    }

    [Fact]
    public async Task Read_view_is_shared_only_for_the_exact_committed_value_and_rechecks_time()
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        var load = gateway.State.Load("worker");
        var before = load.ReadBudget(gateway.Data.CapturePayload(), "worker")!;
        var item = Assert.Single(await gateway.ReserveAsync());
        var payload = gateway.Data.CapturePayload();
        var active = load.ReadBudget(payload, "worker")!;
        Assert.Equal(before.Budget.Revision, active.Budget.Revision);
        Assert.Empty(before.Budget.Slots);
        Assert.Single(active.Budget.Slots);
        Assert.Same(active, load.ReadBudget(payload, "worker"));
        Assert.Same(active.Budget, AdmissionWorker.CurrentBudget(gateway.State, payload, "worker"));
        Assert.Empty(HttpAdmission.Candidates(payload, "worker", active.Budget, clock.Utc.Ticks, false, out _));
        clock.Utc = clock.Utc.AddSeconds(3);
        Assert.Empty(HttpAdmission.Candidates(payload, "worker", active.Budget, clock.Utc.Ticks, false, out _));
        await gateway.Service.ReturnUnsentAsync("worker", item);
        var leader = AdmissionWorker.CurrentBudget(gateway.State, gateway.Data.CapturePayload(), "worker");
        var released = load.ReadBudget(gateway.Data.CapturePayload(), "worker")!;
        Assert.Same(leader, released.Budget);
        Assert.Empty(released.Budget.Slots);
        Assert.Single(active.Budget.Slots);
        Assert.Single(HttpAdmission.Candidates(gateway.Data.CapturePayload(), "worker", released.Budget, clock.Utc.Ticks, false, out int available));
        Assert.Equal(1, available);
    }

    [Fact]
    public async Task Only_the_committing_leader_can_authorize_offload_cleanup()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var message = Assert.Single(await gateway.ReserveAsync(timeout: 30));
        var leader = gateway.Data.Fork();
        long now = gateway.State.Clock.GetUtcNow().Ticks;
        DeadLetterStateMachine.Apply(new()
        {
            Action = DeadLetterAction.Policy, Function = "worker", NowTicks = now,
            Policy = new() { Enabled = true, MaxAgeSeconds = 600, MaxLength = 100 }
        }, leader);
        var reply = new SlimDataBatchOperationResult();
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.IsAny<HttpAdmissionMutation>()))
            .ReturnsAsync((HttpAdmissionMutation command) =>
            {
                HttpAdmissionStore.Apply(command, leader, now, reply);
                return reply;
            });
        using var worker = gateway.Worker();
        using var cancel = new CancellationTokenSource();
        var tracked = new TrackedHttpRequest(0, "worker", MemoryPackSerializer.Deserialize<CustomRequest>(message.Data),
            message.Id, 0, Pod.Ip, "activity", null, cancel, new HashSet<int>(), message.ProducerToken, DispatchKind.Strict);
        await worker.ObserveCompletionAsync(Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)), tracked);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(QueueDispatchState.Empty);
        await worker.DoOneCycleAsync([], new() { ["worker"] = new() { [message.Id] = tracked } }, [], CancellationToken.None);
        Assert.True(reply.Applied);
        Assert.Null(reply.ElementId);
        Assert.False(DeadLetterStateMachine.IsManaged(gateway.Data, "Queue:worker"));
        var body = leader.Hashsets[DeadLetterKeys.Payloads("worker")]["dlq-" + message.Id];
        Assert.Equal("file-0", MemoryPackSerializer.Deserialize<CustomRequest>(body.Span).OffloadedFileId);
        gateway.Files.Verify(f => f.BroadcastFileDeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_idle_worker_expires_a_terminal_202_and_cleans_the_offload_without_another_pop()
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        var message = Assert.Single(await gateway.ReserveAsync());
        Assert.True((await gateway.Service.CompleteAsync("worker", message.Id, 202, message.ProducerToken, "Http")).Applied);
        Assert.Single(gateway.Budget.Contracts);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Files.Setup(f => f.BroadcastFileDeleteAsync("file-0", It.IsAny<CancellationToken>()))
            .Callback(() => cleanup.TrySetResult()).Returns(Task.CompletedTask);
        gateway.Queue.Setup(q => q.GetDispatchStateAsync("worker")).ReturnsAsync(QueueDispatchState.Empty);
        var signal = new SlimDataQueueSignal();
        using var worker = gateway.Worker(signal);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            clock.Utc = clock.Utc.AddSeconds(3);
            signal.Pulse();
            await cleanup.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Empty(gateway.Data.Queues["Queue:worker"]);
            Assert.Empty(gateway.Budget.Contracts);
            Assert.Empty(gateway.Budget.Slots);
            gateway.Queue.Verify(q => q.DequeueAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IList<string>>()), Times.Never);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deployment_deletion_retires_budgets_only_with_a_confirmed_inventory(bool uncertain)
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        if (uncertain) await gateway.Service.FinishAsync("worker", await gateway.Enter(), true);
        var snapshot = new DeploymentsInformations([], new(1, []), []);
        var budgets = AdmissionWorker.BudgetNames(gateway.Data.CapturePayload());
        Assert.Empty(AdmissionWorker.RemovedDeployments(snapshot, gateway.Data.CapturePayload(), 2, budgets));
        if (uncertain)
        {
            var pending = Assert.Single(AdmissionWorker.RemovedDeployments(snapshot with { PresentReplicaIds = ["A"] },
                gateway.Data.CapturePayload(), 2, budgets));
            Assert.True(gateway.Apply(pending).Applied);
            Assert.Equal(0, gateway.Budget.Maximum);
            Assert.True(Assert.Single(gateway.Budget.Slots).Uncertain);
        }
        var removed = Assert.Single(AdmissionWorker.RemovedDeployments(snapshot with { PresentReplicaIds = [] },
            gateway.Data.CapturePayload(), 2, budgets));
        Assert.True(gateway.Apply(removed).Applied);
        Assert.Null(HttpAdmissionStore.Read(gateway.Data.CapturePayload(), "worker"));
    }

    [Fact]
    public async Task Native_scale_to_zero_then_back_before_reconciliation_keeps_the_first_gateway_claim()
    {
        var first = new Gateway(AdmissionMode.Strict);
        var lease = await first.Enter();
        var second = new Gateway(AdmissionMode.Strict);
        second.Data.Replace(first.Data.Capture());
        var idle = second.Function with { Pods = [], Replicas = 0, EndpointReady = false };
        var snapshot = new DeploymentsInformations([idle], new(2, []), []) { PresentReplicaIds = ["A"] };
        var schema = ProcessControlJsonContext.Default.DeploymentsInformations;
        var observed = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(snapshot, schema), schema)!;
        var down = AdmissionWorker.Configuration(second.State, observed, idle, second.Budget, 1)!;
        Assert.Empty(down.Retired);
        second.Apply(down);
        var up = AdmissionWorker.Configuration(second.State, observed with { Functions = [second.Function] },
            second.Function, second.Budget, 1)!;
        second.Apply(up);
        Assert.Equal(429, (await second.Enter()).Error);
        Assert.Equal(lease.Reservation!.Id, Assert.Single(second.Budget.Slots).Id);
    }

    [Fact]
    public async Task Native_topology_started_before_election_cannot_retire_a_live_stream_when_delivered_late()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var empty = gateway.Function with { Pods = [] };
        var snapshot = new DeploymentsInformations([empty], new(1, []), []);
        using var http = new HttpClient(new HttpMessageHandlerStub(async (request, _) =>
        {
            Assert.Equal("/v1/topology", request.RequestUri!.AbsolutePath);
            started.SetResult();
            await deliver.Task;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = System.Net.Http.Json.JsonContent.Create(snapshot, ProcessControlJsonContext.Default.DeploymentsInformations)
            };
        }));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(ProcessKubernetesService.HttpClientName)).Returns(http);
        var settings = new SlimFaasOptions();
        settings.Process.SupervisorUrl = "http://localhost";
        settings.Process.Token = "test-token";
        var service = new ProcessKubernetesService(factory.Object, Microsoft.Extensions.Options.Options.Create(settings));
        var read = service.ListFunctionsAsync("local", snapshot);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var lease = await gateway.Enter();
        long elected = DateTime.UtcNow.Ticks;
        deliver.SetResult();
        var delayed = await read;
        Assert.NotSame(snapshot, delayed);
        Assert.True(delayed.ObservedAtTicks <= elected);
        var configure = AdmissionWorker.Configuration(gateway.State, delayed, delayed.Functions[0], gateway.Budget, 2, elected)!;
        Assert.Empty(configure.Retired);
        gateway.Apply(configure);
        gateway.Apply(new() { Function = "worker", Term = 2, Revision = 3, Maximum = 1, Pods = [new(Pod.Ip, "A", 1, true, true)] });
        Assert.Equal(lease.Reservation!.Id, Assert.Single(gateway.Budget.Slots).Id);
        Assert.False(gateway.Apply(lease.Reservation with { Term = 2, Revision = 3, Id = "second" }).Applied);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public async Task Old_inventory_cannot_retire_a_newer_live_claim_after_election(int skewMs)
    {
        var a = new ManualClock();
        var b = new ManualClock { Utc = a.Utc.AddMilliseconds(skewMs) };
        var gateway = new Gateway(AdmissionMode.Strict, clock: a);
        var stale = new DeploymentsInformations([], new(1, []), [])
        {
            PresentReplicaIds = [], ObservedAtTicks = b.Utc.Ticks
        };
        a.Utc = a.Utc.AddMilliseconds(200);
        var lease = await gateway.Enter();
        b.Utc = b.Utc.AddMilliseconds(300);
        long elected = b.Utc.Ticks;
        var missing = gateway.Function with { Pods = [] };
        var update = AdmissionWorker.Configuration(gateway.State, stale, missing, gateway.Budget, 2, elected)!;
        Assert.Empty(update.Retired);
        Assert.True(gateway.Apply(update).Applied);
        var names = AdmissionWorker.BudgetNames(gateway.Data.CapturePayload());
        var delete = Assert.Single(AdmissionWorker.RemovedDeployments(stale, gateway.Data.CapturePayload(), 2, names, elected));
        Assert.Empty(delete.Retired);
        Assert.True(gateway.Apply(delete).Applied);
        Assert.Equal(lease.Reservation!.Id, Assert.Single(gateway.Budget.Slots).Id);
        Assert.Empty(AdmissionWorker.RemovedDeployments(stale with { ObservedAtTicks = 0 },
            gateway.Data.CapturePayload(), 2, names, elected));
        var fresh = stale with { ObservedAtTicks = elected + 1 };
        Assert.Equal(["A"], AdmissionWorker.Configuration(gateway.State, fresh, missing, gateway.Budget, 2, elected)!.Retired);
        var retire = Assert.Single(AdmissionWorker.RemovedDeployments(fresh, gateway.Data.CapturePayload(), 2, names, elected));
        Assert.True(gateway.Apply(retire).Applied);
        Assert.Null(HttpAdmissionStore.Read(gateway.Data.CapturePayload(), "worker"));
    }

    [Fact]
    public async Task Already_completed_acquisition_after_wait_budget_is_released_without_dispatch()
    {
        var clock = new ManualClock();
        var gateway = new Gateway(AdmissionMode.Strict, clock: clock);
        gateway.Database.Setup(d => d.ExecuteHttpAdmissionAsync(It.Is<HttpAdmissionMutation>(
            m => m.Action == HttpAdmissionAction.Acquire))).Returns((HttpAdmissionMutation operation) =>
        {
            clock.Elapsed += clock.TimestampFrequency * 6;
            return Task.FromResult(gateway.Apply(operation));
        });
        Assert.Equal(503, (await gateway.Enter()).Error);
        Assert.Empty(gateway.Budget.Slots);
        Assert.Equal(0, gateway.State.Demand("worker").Total);
    }

    [Fact]
    public async Task Opting_out_preserves_a_living_uncertain_slot_until_confirmed_retirement()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        await gateway.Service.FinishAsync("worker", await gateway.Enter(), true);
        var f = gateway.Function with { Admission = null };
        foreach (bool replaced in new[] { false, true })
        {
            var pod = replaced ? Pod with { Uid = "B" } : Pod;
            f = f with { Pods = [pod] };
            var snapshot = new DeploymentsInformations([f], new(1, []), []) { PresentReplicaIds = [pod.Uid!] };
            var mutation = AdmissionWorker.Configuration(gateway.State, snapshot, f, gateway.Budget, 1);
            Assert.True(gateway.Apply(Assert.IsType<HttpAdmissionMutation>(mutation)).Applied);
            Assert.Equal(replaced, DurableStreamStore.CanReserve(gateway.Data.CapturePayload(), "worker", Pod.Ip,
                1, 1, DateTime.UtcNow.Ticks));
        }
        Assert.Null(HttpAdmissionStore.Read(gateway.Data.CapturePayload(), "worker"));
    }

    [Fact]
    public async Task Replaced_pod_returns_the_unsent_attempt_and_rejects_the_old_proof()
    {
        var gateway = new Gateway(AdmissionMode.Strict);
        await SlimDataInterpreter.DoListLeftPushBatchAsync(new()
        {
            Items = [new() { Key = "Queue:worker", Identifier = "job", NowTicks = DateTime.UtcNow.Ticks,
                Value = new byte[] { 42 }, RetryTimeout = 30, Retries = [1], HttpStatusCodesWorthRetrying = [500] }]
        }, gateway.Data);
        var original = gateway.Function;
        var service = gateway.Service;
        var first = Assert.Single(await service.DequeueAsync(original, gateway.Queue.Object, [], 1));
        Assert.NotNull(first.ProducerToken);
        Assert.Equal(Pod.EndpointUrl, service.AsyncAddress(original, first.ReservedIp));
        gateway.Function = original with { Pods = [Pod with { Uid = "replacement" }] };
        Assert.Null(service.AsyncAddress(original, first.ReservedIp));
        await service.ReturnUnsentAsync("worker", first);

        gateway.Function = original;
        var retry = Assert.Single(await service.DequeueAsync(original, gateway.Queue.Object, [], 1));
        Assert.Equal(first.TryNumber, retry.TryNumber);
        Assert.NotEqual(first.ProducerToken, retry.ProducerToken);
        Assert.False((await service.CompleteAsync("worker", "job", 200, first.ProducerToken, "Http")).Applied);
        Assert.True((await service.CompleteAsync("worker", "job", 202, retry.ProducerToken, "Http")).Applied);
        Assert.False((await service.CompleteAsync("worker", "job", 200, first.ProducerToken, "Callback")).Applied);
        Assert.True((await service.CompleteAsync("worker", "job", 200, retry.ProducerToken, "Callback")).Applied);
        Assert.Empty(gateway.Data.Queues["Queue:worker"]);
        gateway.Queue.VerifyNoOtherCalls();
    }
}
