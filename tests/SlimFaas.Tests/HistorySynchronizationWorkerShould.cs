using MemoryPack;
using SlimData.Commands;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using SlimFaas;
using SlimFaas.Database;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas.Tests;

public class HistorySynchronizationWorkerShould
{
    private static AutoScaler CreateAutoScalerForTests()
    {
        // Snapshot minimal pour satisfaire le PromQlMiniEvaluator,
        // il ne sera pas utilisé dans ce test.
        PromQlMiniEvaluator.SnapshotProvider snapshotProvider = () =>
        {
            var metrics = new Dictionary<string, double> { { "dummy_metric", 1.0 } };
            var pod = new Dictionary<string, IReadOnlyDictionary<string, double>>
            {
                { "pod-0", metrics }
            };
            var deployment = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>>
            {
                { "dummy-deploy", pod }
            };
            var root = new Dictionary<long, IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>>>
            {
                { 1L, deployment }
            };
            return root;
        };

        var evaluator = new PromQlMiniEvaluator(snapshotProvider);
        var store = new InMemoryAutoScalerStore();
        return new AutoScaler(new PrometheusScalerProvider(evaluator), store, logger: null);
    }

    [Fact]
    public async Task Pass_preserves_requests_during_the_read_and_clamps_both_skewed_clocks()
    {
        var memory = new HistoryHttpMemoryService();
        var db = new Mock<IDatabaseService>();
        var replicas = new Mock<IReplicasService>();
        string[] names = ["request", "local", "remote", "unchanged"];
        replicas.SetupGet(r => r.Deployments).Returns(new DeploymentsInformations(
            names.Select(name => new DeploymentInformation(name, "default", [], new(), 1)).ToList(), new(1, []), []));
        memory.SetTickLastCall("local", DateTime.MaxValue.Ticks);
        memory.SetTickLastCall("unchanged", 12);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        db.Setup(d => d.GetAsync("TicksLastCall:request")).Returns(() =>
        {
            started.SetResult();
            return read.Task;
        });
        db.Setup(d => d.GetAsync("TicksLastCall:local")).ReturnsAsync((byte[]?)null);
        db.Setup(d => d.GetAsync("TicksLastCall:remote")).ReturnsAsync(MemoryPackSerializer.Serialize(DateTime.MaxValue.Ticks));
        db.Setup(d => d.GetAsync("TicksLastCall:unchanged")).ReturnsAsync(MemoryPackSerializer.Serialize(12L));
        var stored = new Dictionary<string, long>(StringComparer.Ordinal);
        db.Setup(d => d.SetAsync(It.IsAny<string>(), It.IsAny<byte[]?>(), 2592000000,
                KeyValueOperation.Set, 0, 0))
            .Callback<string, byte[]?, long?, KeyValueOperation, long, decimal>((key, value, _, _, _, _) =>
                stored.Add(key, MemoryPackSerializer.Deserialize<long>(value)));
        using var worker = new HistorySynchronizationWorker(replicas.Object, memory, new(db.Object),
            Mock.Of<ILogger<HistorySynchronizationWorker>>(), Mock.Of<ISlimDataStatus>(),
            Microsoft.Extensions.Options.Options.Create(new WorkersOptions()));

        long before = DateTime.UtcNow.Ticks;
        var pass = worker.SynchronizeAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        memory.SetTickLastCall("request", before);
        read.SetResult(MemoryPackSerializer.Serialize(1L));
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(before, memory.GetTicksLastCall("request"));
        Assert.Equal(before, stored["TicksLastCall:request"]);
        Assert.InRange(memory.GetTicksLastCall("remote"), before, DateTime.UtcNow.Ticks);
        Assert.InRange(memory.GetTicksLastCall("local"), before, DateTime.UtcNow.Ticks);
        Assert.Equal(memory.GetTicksLastCall("local"), stored["TicksLastCall:local"]);
        Assert.Equal(2, stored.Count);
    }

    [Fact]
    public async Task SyncLastTicksBetweenDatabaseAndMemory()
    {
        var logger = new Mock<ILogger<HistorySynchronizationWorker>>();
        var redisMockService = new DatabaseMockService();
        var historyHttpRedisService = new HistoryHttpDatabaseService(redisMockService);

        var kubernetesService = new Mock<IKubernetesService>();
        var deploymentsInformations = new DeploymentsInformations(
            new List<DeploymentInformation>
            {
                new("fibonacci1", "default", Replicas: 1, Pods: new List<PodInformation>(), Configuration: new SlimFaasConfiguration()),
                new("fibonacci2", "default", Replicas: 0, Pods: new List<PodInformation>(), Configuration: new SlimFaasConfiguration())
            },
            new SlimFaasDeploymentInformation(1, new List<PodInformation>()),
            new List<PodInformation>());

        kubernetesService
            .Setup(k => k.ListFunctionsAsync(It.IsAny<string>(), It.IsAny<DeploymentsInformations>()))
            .ReturnsAsync(deploymentsInformations);

        var historyHttpMemoryService = new HistoryHttpMemoryService();
        var loggerReplicasService = new Mock<ILogger<ReplicasService>>();

        var autoScaler = CreateAutoScalerForTests();

        // Nouveau : registry pour coller à la signature de ReplicasService
        var metricsRegistry = new Mock<IRequestedMetricsRegistry>().Object;

        var slimFaasOptions = Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions
        {
            PodScaledUpByDefaultWhenInfrastructureHasNeverCalled = false
        });

        var replicasService = new ReplicasService(
            kubernetesService.Object,
            historyHttpMemoryService,
            autoScaler,
            loggerReplicasService.Object,
            metricsRegistry,
            slimFaasOptions);

        var slimDataStatus = new Mock<ISlimDataStatus>();
        slimDataStatus.Setup(s => s.WaitForReadyAsync()).Returns(Task.CompletedTask);

        await replicasService.SyncDeploymentsAsync("default");

        long firstTicks = 1L;
        await historyHttpRedisService.SetTickLastCallAsync("fibonacci1", firstTicks);

        var workersOptions = Microsoft.Extensions.Options.Options.Create(new WorkersOptions
        {
            HistorySynchronizationDelayMilliseconds = 100
        });

        var service = new HistorySynchronizationWorker(
            replicasService,
            historyHttpMemoryService,
            historyHttpRedisService,
            logger.Object,
            slimDataStatus.Object,
            workersOptions);

        using var cts = new CancellationTokenSource();
        var task = service.StartAsync(cts.Token);

        await Task.Delay(500);
        long ticksFirstCallAsync = historyHttpMemoryService.GetTicksLastCall("fibonacci1");
        Assert.Equal(firstTicks, ticksFirstCallAsync);

        long secondTicks = 2L;
        historyHttpMemoryService.SetTickLastCall("fibonacci1", secondTicks);

        await Task.Delay(200);
        long ticksSecondCallAsync = await historyHttpRedisService.GetTicksLastCallAsync("fibonacci1");
        Assert.Equal(secondTicks, ticksSecondCallAsync);

        await cts.CancelAsync();
        await task;

        Assert.True(task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ActiveCall_KeepsRefreshingSharedHistoryUntilItCompletes()
    {
        const string functionName = "long-running";
        var deployments = new DeploymentsInformations(
            [new DeploymentInformation(
                functionName,
                "default",
                [],
                new SlimFaasConfiguration(),
                Replicas: 1)],
            new SlimFaasDeploymentInformation(1, []),
            []);
        var replicasService = new Mock<IReplicasService>();
        replicasService.SetupGet(service => service.Deployments).Returns(deployments);
        var database = new DatabaseMockService();
        var persisted = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedDatabase = new Mock<IDatabaseService>();
        observedDatabase.Setup(service => service.GetAsync(It.IsAny<string>()))
            .Returns((string key) => database.GetAsync(key));
        observedDatabase.Setup(service => service.SetAsync(It.IsAny<string>(), It.IsAny<byte[]?>(),
                It.IsAny<long?>(), It.IsAny<KeyValueOperation>(), It.IsAny<long>(), It.IsAny<decimal>()))
            .Returns(async (string key, byte[]? value, long? ttl, KeyValueOperation operation, long delta, decimal floatDelta) =>
            {
                var result = await database.SetAsync(key, value, ttl, operation, delta, floatDelta);
                if (key == $"TicksLastCall:{functionName}")
                    persisted.TrySetResult(MemoryPackSerializer.Deserialize<long>(value));
                return result;
            });
        var databaseHistory = new HistoryHttpDatabaseService(observedDatabase.Object);
        var memoryHistory = new HistoryHttpMemoryService();
        var slimDataStatus = new Mock<ISlimDataStatus>();
        slimDataStatus.Setup(service => service.WaitForReadyAsync()).Returns(Task.CompletedTask);
        using var worker = new HistorySynchronizationWorker(
            replicasService.Object,
            memoryHistory,
            databaseHistory,
            new Mock<ILogger<HistorySynchronizationWorker>>().Object,
            slimDataStatus.Object,
            Microsoft.Extensions.Options.Options.Create(new WorkersOptions
            {
                HistorySynchronizationDelayMilliseconds = 20
            }));

        memoryHistory.BeginActiveCall(functionName);
        long startedTicks = memoryHistory.GetTicksLastCall(functionName);
        using var cancellation = new CancellationTokenSource();
        Task running = worker.StartAsync(cancellation.Token);

        try
        {
            long persistedTicks = await persisted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(persistedTicks > startedTicks);
            Assert.True(await databaseHistory.GetTicksLastCallAsync(functionName) >= persistedTicks);
            Assert.True(memoryHistory.HasActiveCalls(functionName));
        }
        finally
        {
            memoryHistory.EndActiveCall(functionName);
            await cancellation.CancelAsync();
            await worker.StopAsync(CancellationToken.None);
            await running;
        }
        Assert.False(memoryHistory.HasActiveCalls(functionName));
    }

    [Fact]
    public async Task LogErrorWhenExceptionIsThrown()
    {
        var logger = new Mock<ILogger<HistorySynchronizationWorker>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var redisMockService = new DatabaseMockService();
        var historyHttpRedisService = new HistoryHttpDatabaseService(redisMockService);
        var historyHttpMemoryService = new HistoryHttpMemoryService();
        var replicasService = new Mock<IReplicasService>();
        replicasService.Setup(r => r.Deployments).Throws(new InvalidOperationException());

        var slimDataStatus = new Mock<ISlimDataStatus>();
        slimDataStatus.Setup(s => s.WaitForReadyAsync()).Returns(Task.CompletedTask);

        var workersOptions = Microsoft.Extensions.Options.Options.Create(new WorkersOptions
        {
            HistorySynchronizationDelayMilliseconds = 10
        });

        var service = new HistorySynchronizationWorker(
            replicasService.Object,
            historyHttpMemoryService,
            historyHttpRedisService,
            logger.Object,
            slimDataStatus.Object,
            workersOptions);

        using var cts = new CancellationTokenSource();
        var task = service.StartAsync(cts.Token);
        await Task.Delay(100);

        logger.Verify(l => l.Log(
            LogLevel.Error,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception>(),
            (Func<It.IsAnyType, Exception?, string>)It.IsAny<object>()), Times.AtLeastOnce);

        await cts.CancelAsync();
        await task;
        Assert.True(task.IsCompletedSuccessfully);
    }
}
