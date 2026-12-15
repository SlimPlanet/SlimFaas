using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using DotNext;
using DotNext.Buffers;
using DotNext.Diagnostics;
using DotNext.IO;
using DotNext.Net.Cluster;
using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Net.Cluster.Consensus.Raft.Http;
using MemoryPack;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SlimFaas.Database;
using SlimFaas;
using SlimData.Commands;
using Xunit.Abstractions;

namespace SlimData.Tests;

[ExcludeFromCodeCoverage]
internal sealed class AdvancedDebugProvider : Disposable, ILoggerProvider
{
    private readonly string prefix;

    internal AdvancedDebugProvider(string prefix) => this.prefix = prefix;

    public ILogger CreateLogger(string name) => new Logger(name, prefix);

    private sealed class Logger : ILogger
    {
        private readonly string prefix, name;

        internal Logger(string name, string prefix)
        {
            this.prefix = prefix;
            this.name = name;
        }

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull
            => NullLogger.Instance.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => Debugger.IsAttached && logLevel is not LogLevel.None;

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            string? message = formatter?.Invoke(state, exception);

            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            BufferWriterSlim<char> buffer = new BufferWriterSlim<char>(stackalloc char[128]);
            //buffer.WriteString($"[{prefix}]({new Timestamp()}){logLevel}: {message}");

            if (exception is not null)
            {
                buffer.Write(Environment.NewLine);
                buffer.Write(Environment.NewLine);
                buffer.Write(exception.ToString());
            }

            message = buffer.ToString();
            buffer.Dispose();

            Debug.WriteLine(message, name);
        }
    }
}

[ExcludeFromCodeCoverage]
internal static class TestLoggers
{
    private static AdvancedDebugProvider CreateProvider(this string prefix, IServiceProvider services)
        => new(prefix);

    internal static ILoggingBuilder AddDebugLogger(this ILoggingBuilder builder, string prefix)
    {
        AddDebugLogger(prefix, builder);
        return builder;
    }

    private static void AddDebugLogger(this string prefix, ILoggingBuilder builder)
        => builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ILoggerProvider, AdvancedDebugProvider>(prefix.CreateProvider));

    internal static ILoggerFactory CreateDebugLoggerFactory(string prefix, Action<ILoggingBuilder> builder)
        => LoggerFactory.Create(prefix.AddDebugLogger + builder);
}

[ExcludeFromCodeCoverage]
internal class LeaderChangedEvent : TaskCompletionSource<IClusterMember>
{
    internal LeaderChangedEvent()
        : base(TaskCreationOptions.RunContinuationsAsynchronously)
    {
    }

    internal void OnLeaderChanged(ICluster sender, IClusterMember? leader)
    {
        if (leader is not null)
        {
            TrySetResult(leader);
        }
    }
}

internal sealed class LeaderTracker : LeaderChangedEvent, IClusterMemberLifetime
{
    void IClusterMemberLifetime.OnStart(IRaftCluster cluster, IDictionary<string, string> metadata)
        => cluster.LeaderChanged += OnLeaderChanged;

    void IClusterMemberLifetime.OnStop(IRaftCluster cluster)
        => cluster.LeaderChanged -= OnLeaderChanged;
}

public class RaftClusterTests(ITestOutputHelper output)
{
    private protected static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    private protected static readonly TimeSpan BusyMembershipCatchUpTimeout = TimeSpan.FromSeconds(60);

    private static async Task<IHost> CreateHostAsync<TStartup>(int port, IDictionary<string, string> configuration,
        IClusterMemberLifetime? configurator = null,
        Func<TimeSpan, IRaftClusterMember, IFailureDetector>? failureDetectorFactory = null)
        where TStartup : class
    {
        var host = new HostBuilder()
            .ConfigureWebHost(webHost => webHost.UseKestrel(options => options.ListenLocalhost(port))
                .ConfigureServices(services =>
                {
                    if (configurator is not null)
                    {
                        services.AddSingleton(configurator);
                    }

                    if (failureDetectorFactory is not null)
                    {
                        services.AddSingleton(failureDetectorFactory);
                    }

                    services.AddSingleton<IDatabaseService, SlimDataService>();
                    services.AddHttpClient(SlimDataService.HttpClientName)
                        .SetHandlerLifetime(TimeSpan.FromMinutes(5))
                        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = true });
                })
                .UseStartup<TStartup>()
            )
            .ConfigureHostOptions(static options => options.ShutdownTimeout = DefaultTimeout)
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(configuration.ToDictionary(kv => kv.Key, kv => (string?)kv.Value)))
            .ConfigureLogging(builder => builder.AddDebugLogger(port.ToString()).SetMinimumLevel(LogLevel.Debug))
            .JoinCluster()
            .Build();
        await host.Services.GetRequiredService<SlimPersistentState>().RestoreAsync(CancellationToken.None);
        return host;
    }

    private static IRaftHttpCluster GetLocalClusterView(IHost host)
        => host.Services.GetRequiredService<IRaftHttpCluster>();

    public static string GetTemporaryDirectory()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        if (File.Exists(tempDirectory))
        {
            return GetTemporaryDirectory();
        }

        Directory.CreateDirectory(tempDirectory);
        return tempDirectory;
    }

    [Fact(Timeout = 120000)]
    public async Task MessageExchange()
    {
        var elapsed = Stopwatch.StartNew();
        void Phase(string name) => output.WriteLine($"{elapsed.Elapsed.TotalSeconds:F1}s: {name}");
        Phase("bootstrap");
        // This test exercises data and membership with a stable leader. Coverage on
        // Windows can exceed sub-second election windows; dedicated recovery tests
        // exercise leader replacement explicitly. Keep normal Raft elections enabled.
        Dictionary<string, string> config1 = new()
        {
            { "partitioning", "false" },
            { "lowerElectionTimeout", "3000" },
            { "upperElectionTimeout", "6000" },
            { "publicEndPoint", "http://localhost:3262/" },
            { "coldStart", "true" },
            { "warmupRounds", "512" },
            { "requestTimeout", "00:01:00" },
            { SlimPersistentState.LogLocation, GetTemporaryDirectory() }
        };

        Dictionary<string, string> config2 = new()
        {
            { "partitioning", "false" },
            { "lowerElectionTimeout", "3000" },
            { "upperElectionTimeout", "6000" },
            { "publicEndPoint", "http://localhost:3263/" },
            { "coldStart", "false" },
            { "warmupRounds", "512" },
            { "requestTimeout", "00:01:00" },
            { SlimPersistentState.LogLocation, GetTemporaryDirectory() }
        };

        Dictionary<string, string> config3 = new()
        {
            { "partitioning", "false" },
            { "lowerElectionTimeout", "3000" },
            { "upperElectionTimeout", "6000" },
            { "publicEndPoint", "http://localhost:3264/" },
            { "coldStart", "false" },
            { "warmupRounds", "512" },
            { "requestTimeout", "00:01:00" },
            { SlimPersistentState.LogLocation, GetTemporaryDirectory() }
        };

        LeaderTracker listener = new();
        using IHost host1 = await CreateHostAsync<Startup>(3262, config1, listener);
        await host1.StartAsync();
        Assert.True(GetLocalClusterView(host1).Readiness.IsCompletedSuccessfully);

        using IHost host2 = await CreateHostAsync<Startup>(3263, config2);
        await host2.StartAsync();

        using IHost host3 = await CreateHostAsync<Startup>(3264, config3);
        await host3.StartAsync();

        using (var electionTimeout = new CancellationTokenSource(DefaultTimeout))
        {
            while (GetLocalClusterView(host1).Leader is null)
                await Task.Delay(50, electionTimeout.Token);
        }

        using (var protocolTimeout = new CancellationTokenSource(DefaultTimeout))
        {
            var protocol = host1.Services.GetRequiredService<ISlimDataProtocolCompatibility>();
            while (!protocol.IsCompatible)
                await Task.Delay(50, protocolTimeout.Token);
        }

        Phase("join second member");
        var membershipCoordinator = host1.Services.GetRequiredService<ClusterMembershipCoordinator>();
        Assert.True(await membershipCoordinator.AddMemberAsync(
            GetLocalClusterView(host2).LocalMemberAddress,
            CancellationToken.None));
        await GetLocalClusterView(host2).Readiness.WaitAsync(DefaultTimeout);

        Phase("populate before third member");
        IDatabaseService databaseServiceMaster = host1.Services.GetRequiredService<IDatabaseService>();
        // DotNext starts a new member at the leader's last index and backs up one index per warmup round.
        // Keep the lag well above its default of 10 to cover fresh followers joining an active cluster.
        const int entriesBeforeThirdMember = 128;
        for (var i = 0; i < entriesBeforeThirdMember; i++)
        {
            await databaseServiceMaster.SetAsync(
                $"pre-third-member-{i}",
                Encoding.UTF8.GetBytes(i.ToString()));
        }

        await GetLocalClusterView(host1).ForceReplicationAsync();
        Assert.True(GetLocalClusterView(host1).AuditTrail.LastEntryIndex > entriesBeforeThirdMember);

        async Task<bool> AddThirdMemberAsync() =>
            await membershipCoordinator.AddMemberAsync(
                GetLocalClusterView(host3).LocalMemberAddress,
                CancellationToken.None);

        Phase("join third member with concurrent writes");
        var addThirdMemberTask = AddThirdMemberAsync();
        var concurrentWritesDuringMemberAdd = Enumerable.Range(0, 5)
            .Select(i => databaseServiceMaster.SetAsync(
                $"member-add-kv-{i}",
                Encoding.UTF8.GetBytes(i.ToString())))
            .ToArray();

        Assert.True(await addThirdMemberTask);
        await Task.WhenAll(concurrentWritesDuringMemberAdd);
        await GetLocalClusterView(host3).Readiness.WaitAsync(BusyMembershipCatchUpTimeout);
        await GetLocalClusterView(host1).ForceReplicationAsync();

        IDatabaseService[] readServices =
        [
            databaseServiceMaster,
            host2.Services.GetRequiredService<IDatabaseService>(),
            host3.Services.GetRequiredService<IDatabaseService>()
        ];

        Phase("read-after-write on each member");
        const int readAfterWriteIterations = 16;
        for (var i = 0; i < readAfterWriteIterations; i++)
        {
            var expected = $"version-{i:D2}";
            await databaseServiceMaster.SetAsync(
                "read-after-write",
                Encoding.UTF8.GetBytes(expected));

            foreach (IDatabaseService readService in readServices)
            {
                var actual = await readService.GetAsync("read-after-write");
                Assert.Equal(expected, Encoding.UTF8.GetString(actual ?? []));
            }
        }

        IDatabaseService databaseServiceSlave = host3.Services.GetRequiredService<IDatabaseService>();
        Phase("remove and re-add live third member");
        var thirdMemberEndpoint = GetLocalClusterView(host3).LocalMemberAddress;
        Assert.True(await membershipCoordinator.RemoveMemberAsync(
            thirdMemberEndpoint,
            CancellationToken.None));
        await WaitForMembershipCountAsync(GetLocalClusterView(host1), 2, CancellationToken.None);
        await WaitForMembershipCountAsync(GetLocalClusterView(host2), 2, CancellationToken.None);

        await databaseServiceMaster.SetAsync(
            "membership-scale-down",
            Encoding.UTF8.GetBytes("written-with-two-members"));
        await GetLocalClusterView(host1).ForceReplicationAsync();

        Assert.True(await membershipCoordinator.AddMemberAsync(
            thirdMemberEndpoint,
            CancellationToken.None));
        await WaitForMembershipCountAsync(GetLocalClusterView(host1), 3, CancellationToken.None);
        await WaitForMembershipCountAsync(GetLocalClusterView(host2), 3, CancellationToken.None);
        await WaitForMembershipCountAsync(GetLocalClusterView(host3), 3, CancellationToken.None);
        await GetLocalClusterView(host1).ForceReplicationAsync();
        await WaitForValueAsync(
            databaseServiceSlave,
            "membership-scale-down",
            "written-with-two-members",
            CancellationToken.None);

        Phase("incompatible entry handling");
        using (var incompatibleEntryTimeout = new CancellationTokenSource(DefaultTimeout))
        {
            var leader = GetLocalClusterView(host1);
            await leader.ReplicateAsync(
                new IncompatibleCommandLogEntry(leader.Term, ListRightPopCommand.Id, [0]),
                incompatibleEntryTimeout.Token);
            await leader.ForceReplicationAsync(incompatibleEntryTimeout.Token);

            var states = new[] { host1, host2, host3 }
                .Select(host => host.Services.GetRequiredService<SlimPersistentState>())
                .ToArray();
            while (states.Any(state => state.GetSkippedCommandMetrics()
                       .All(metric => metric.CommandId != ListRightPopCommand.Id || metric.Count < 1L)))
            {
                await Task.Delay(25, incompatibleEntryTimeout.Token);
            }

            Assert.All(states, state => Assert.Contains(
                state.GetSkippedCommandMetrics(),
                metric => metric.CommandId == ListRightPopCommand.Id && metric.Count == 1L));
        }

        for (var i = 0; i < concurrentWritesDuringMemberAdd.Length; i++)
            Assert.Equal(i.ToString(), Encoding.UTF8.GetString(await databaseServiceMaster.GetAsync($"member-add-kv-{i}") ?? []));

        Phase("data and queue operations");
        await databaseServiceSlave.SetAsync("key1", MemoryPackSerializer.Serialize("value1") );
        Assert.Equal("value1", MemoryPackSerializer.Deserialize<string>(await databaseServiceMaster.GetAsync("key1")));
        await GetLocalClusterView(host1).ForceReplicationAsync();
        Assert.Equal("value1", MemoryPackSerializer.Deserialize<string>(await databaseServiceSlave.GetAsync("key1")));

        const long incrementTtlMs = 20_000L;
        var beforeIncrementTicks = DateTime.UtcNow.Ticks;
        var incrementResult = await databaseServiceSlave.SetAsync(
            "counter1",
            timeToLiveMilliseconds: incrementTtlMs,
            operation: KeyValueOperation.IncrementInteger,
            integerDelta: 1);
        var afterIncrementTicks = DateTime.UtcNow.Ticks;
        Assert.Equal(KeyValueCommandStatus.Applied, incrementResult.Status);
        Assert.Equal(1L, incrementResult.IntegerValue);
        await GetLocalClusterView(host1).ForceReplicationAsync();
        Assert.Equal("1", Encoding.UTF8.GetString(await databaseServiceMaster.GetAsync("counter1") ?? []));
        var counterTtlKey = SlimDataInterpreter.TtlKey("counter1");
        var leaderState = ((ISupplier<SlimDataPayload>)host1.Services
            .GetRequiredService<SlimPersistentState>()).Invoke();
        Assert.True(leaderState.KeyValues.TryGetValue(counterTtlKey, out var counterTtlBytes));
        Assert.InRange(
            BitConverter.ToInt64(counterTtlBytes.Span),
            beforeIncrementTicks + incrementTtlMs * TimeSpan.TicksPerMillisecond,
            afterIncrementTicks + incrementTtlMs * TimeSpan.TicksPerMillisecond);

        const int parallelIncrements = 20;
        var incrementTasks = Enumerable.Range(0, parallelIncrements)
            .Select(_ => databaseServiceSlave.SetAsync(
                "counter-batch",
                operation: KeyValueOperation.IncrementInteger,
                integerDelta: 1))
            .ToArray();

        var batchResults = await Task.WhenAll(incrementTasks);
        Assert.All(batchResults, result => Assert.Equal(KeyValueCommandStatus.Applied, result.Status));
        Assert.Equal(
            Enumerable.Range(1, parallelIncrements).Select(i => (long)i),
            batchResults.Select(result => result.IntegerValue!.Value).OrderBy(value => value));
        await GetLocalClusterView(host1).ForceReplicationAsync();
        Assert.Equal(parallelIncrements.ToString(), Encoding.UTF8.GetString(await databaseServiceMaster.GetAsync("counter-batch") ?? []));

        using (var source = new CancellationTokenSource(DefaultTimeout))
        {
            var leaderCluster = host1.Services.GetRequiredService<IRaftCluster>();
            var nowTicks = DateTime.UtcNow.Ticks;
            var mixedResponse = await Endpoints.AddKeyValueBatchCommand(
                new KeyValueBatchRequest([
                    new KeyValueBatchItem(
                        KeyValueOperation.Set,
                        "kv-batch-a",
                        Encoding.UTF8.GetBytes("a"),
                        null,
                        0,
                        0,
                        nowTicks),
                    new KeyValueBatchItem(
                        KeyValueOperation.IncrementInteger,
                        "kv-batch-b",
                        Array.Empty<byte>(),
                        null,
                        7,
                        0,
                        nowTicks),
                    new KeyValueBatchItem(
                        KeyValueOperation.Set,
                        "kv-batch-c",
                        Encoding.UTF8.GetBytes("c"),
                        null,
                        0,
                        0,
                        nowTicks)
                ]),
                leaderCluster,
                source);

            Assert.All(mixedResponse.Results, result => Assert.Equal(KeyValueCommandStatus.Applied, result.Status));
            Assert.Equal(7L, mixedResponse.Results[1].IntegerValue);
        }

        await GetLocalClusterView(host1).ForceReplicationAsync();
        Assert.Equal("a", Encoding.UTF8.GetString(await databaseServiceSlave.GetAsync("kv-batch-a") ?? []));
        Assert.Equal("7", Encoding.UTF8.GetString(await databaseServiceSlave.GetAsync("kv-batch-b") ?? []));
        Assert.Equal("c", Encoding.UTF8.GetString(await databaseServiceSlave.GetAsync("kv-batch-c") ?? []));

        //await databaseServiceSlave.DeleteAsync("key1");
        //Assert.Null(await databaseServiceMaster.GetAsync("key1"));
        //await GetLocalClusterView(host1).ForceReplicationAsync();
        //Assert.Null(await databaseServiceSlave.GetAsync("key1"));

        async Task SynchronizeFollowerReaderAsync()
        {
            using var timeout = new CancellationTokenSource(DefaultTimeout);
            await GetLocalClusterView(host3).ApplyReadBarrierAsync(ReadBarrierType.Weak, timeout.Token);
        }

        await databaseServiceSlave.HashSetAsync("hashsetKey1",
            new Dictionary<string, byte[]> { { "field1",MemoryPackSerializer.Serialize("value1") }, { "field2", MemoryPackSerializer.Serialize("value2") } });
        await GetLocalClusterView(host1).ForceReplicationAsync();
        // ForceReplicationAsync advances the leader; the follower can still have
        // the previous commit index. Synchronize before asserting its local hash view.
        await SynchronizeFollowerReaderAsync();
        IDictionary<string, byte[]> hashGet = await databaseServiceSlave.HashGetAllAsync("hashsetKey1");

        Assert.Equal("value1", MemoryPackSerializer.Deserialize<string>(hashGet["field1"]));
        Assert.Equal("value2", MemoryPackSerializer.Deserialize<string>(hashGet["field2"]));

        await databaseServiceSlave.HashSetDeleteAsync("hashsetKey1", "field1");
        await GetLocalClusterView(host1).ForceReplicationAsync();
        await SynchronizeFollowerReaderAsync();
        hashGet = await databaseServiceSlave.HashGetAllAsync("hashsetKey1");
        Assert.Single(hashGet);

        await databaseServiceSlave.HashSetAsync("hashsetKey1",
            new Dictionary<string, byte[]> { { "field3",MemoryPackSerializer.Serialize("value3") } });
        await databaseServiceSlave.HashSetDeleteAsync("hashsetKey1");
        await GetLocalClusterView(host1).ForceReplicationAsync();
        await SynchronizeFollowerReaderAsync();
        hashGet = await databaseServiceSlave.HashGetAllAsync("hashsetKey1");
        Assert.Empty(hashGet);

       const string customElementId = "custom-list-element-id";
       var customElementIdReturned = await databaseServiceSlave.ListLeftPushAsync(
           "listKeyCustom",
           MemoryPackSerializer.Serialize("value-custom"),
           new RetryInformation([], 30, []),
           customElementId);
       Assert.Equal(customElementId, customElementIdReturned);
       await GetLocalClusterView(host1).ForceReplicationAsync();
       var customElementList = await WaitForQueueCountAsync(
           databaseServiceSlave,
           "listKeyCustom",
           expectedCount: 1,
           CancellationToken.None);
       Assert.Single(customElementList);
       Assert.Equal(customElementId, customElementList[0].Id);

       await databaseServiceSlave.ListLeftPushAsync("listKey1",   MemoryPackSerializer.Serialize("value1"), new RetryInformation([], 30, []));
       await GetLocalClusterView(host1).ForceReplicationAsync();
       var listLength = await WaitForQueueCountAsync(
           databaseServiceSlave,
           "listKey1",
           expectedCount: 1,
           CancellationToken.None);
       Assert.Single(listLength);

        IList<QueueData>? listRightPop = await databaseServiceSlave.ListRightPopAsync("listKey1", Guid.NewGuid().ToString());
        Assert.NotNull(listRightPop);
        Assert.Equal("value1", MemoryPackSerializer.Deserialize<string>(listRightPop.First().Data));

        ListQueueItemStatus queueItemStatus = new()
        {
            Items = new List<QueueItemStatus> {  },
        };
        foreach (QueueData queueData in listRightPop)
        {
            queueItemStatus.Items.Add(new QueueItemStatus
            {
                Id = queueData.Id,
                HttpCode = 200,
            });
        }
        await databaseServiceSlave.ListCallbackAsync("listKey1", queueItemStatus);

        await GetLocalClusterView(host1).ForceReplicationAsync();
        // Queue counts are a local follower view, just like the hash reads above.
        // The leader's replication completion does not prove this follower applied the callback.
        await SynchronizeFollowerReaderAsync();
        var listLength2 = await databaseServiceSlave.ListCountElementAsync("listKey1", new List<CountType>() { CountType.Available });

        Assert.Empty(listLength2);

        // Test Batch Queue Insert
        IList<Task<string>> tasks = new List<Task<string>>();
        const int queuedItems = 200;
        for (int i = 0; i < queuedItems; i++)
            tasks.Add(databaseServiceSlave.ListLeftPushAsync("listKey1",   MemoryPackSerializer.Serialize("value" + i), new RetryInformation([], 30, [])));

        await Task.WhenAll(tasks);

        await GetLocalClusterView(host1).ForceReplicationAsync();
        var listLength3 = await WaitForQueueCountAsync(
            databaseServiceSlave,
            "listKey1",
            queuedItems,
            CancellationToken.None);
        Assert.Equal(queuedItems, listLength3.Count);

        var persistentStates = new[] { host1, host2, host3 }
            .Select(host => host.Services.GetRequiredService<SlimPersistentState>())
            .ToArray();
        using (var queueReplicationTimeout = new CancellationTokenSource(DefaultTimeout))
        {
            while (persistentStates.Any(state =>
                       !state.SlimDataState.Queues.TryGetValue("listKey1", out var queue) ||
                       queue.Length != queuedItems))
            {
                await Task.Delay(25, queueReplicationTimeout.Token);
            }
        }

        Assert.All(persistentStates, state => Assert.DoesNotContain(
            state.GetSkippedCommandMetrics(),
            metric => metric.CommandId == ListLeftPushBatchCommand.Id));

        Phase("leader failover and deduplication");
        var failoverRequest = new SlimDataCommandBatchRequest
        {
            ProducerId = "raft-failover-producer",
            GenerationId = "raft-failover-generation",
            Sequence = 1,
            RequestId = "raft-failover-request",
            Operations =
            [
                new SlimDataBatchOperation
                {
                    Kind = SlimDataBatchOperationKind.KeyValue,
                    RequestId = "raft-failover-increment",
                    Key = "raft-failover-counter",
                    KeyValueOperation = KeyValueOperation.IncrementInteger,
                    IntegerDelta = 1,
                    NowTicks = DateTime.UtcNow.Ticks
                }
            ]
        };
        var clusterHosts = new[] { host1, host2, host3 };
        var previousLeaderHost = clusterHosts.Single(
            host => !GetLocalClusterView(host).LeadershipToken.IsCancellationRequested);
        var previousLeader = GetLocalClusterView(previousLeaderHost);

        // The command is committed, but its response is deliberately discarded to simulate
        // a connection loss after commit and before the producer receives the acknowledgement.
        _ = await Endpoints.ExecuteCommandBatchCommandAsync(
            new SlimDataRaftBatchEnvelope { Requests = [failoverRequest] },
            previousLeader,
            CancellationToken.None);
        await previousLeader.ForceReplicationAsync();
        await previousLeaderHost.StopAsync();

        var survivingHosts = clusterHosts.Where(host => !ReferenceEquals(host, previousLeaderHost)).ToArray();
        IHost newLeaderHost;
        using (var electionTimeout = new CancellationTokenSource(DefaultTimeout))
        {
            while (true)
            {
                electionTimeout.Token.ThrowIfCancellationRequested();
                newLeaderHost = survivingHosts.FirstOrDefault(
                    host => !GetLocalClusterView(host).LeadershipToken.IsCancellationRequested)!;
                if (newLeaderHost is not null)
                    break;

                await Task.Delay(25, electionTimeout.Token);
            }
        }

        var replay = Assert.Single(await Endpoints.ExecuteCommandBatchCommandAsync(
            new SlimDataRaftBatchEnvelope { Requests = [failoverRequest] },
            GetLocalClusterView(newLeaderHost),
            CancellationToken.None));
        Assert.True(replay.Duplicate);
        Assert.Equal(1L, Assert.Single(replay.Results).KeyValueResult?.IntegerValue);

        // Leadership can change again after the replay response. Verify application
        // on every survivor below instead of forcing replication through a stale leader.
        foreach (var survivingHost in survivingHosts)
        {
            var survivorState = survivingHost.Services.GetRequiredService<SlimPersistentState>();
            using var replicationTimeout = new CancellationTokenSource(DefaultTimeout);
            while (!survivorState.SlimDataState.KeyValues.TryGetValue(
                       "raft-failover-counter",
                       out var counter) ||
                   Encoding.UTF8.GetString(counter.Span) != "1")
            {
                await Task.Delay(25, replicationTimeout.Token);
            }
        }

        Phase("shutdown surviving members");
        // The previous leader was already stopped for the failover assertion.
        // Stop survivors together so neither waits for an already-stopped peer.
        await Task.WhenAll(survivingHosts.Select(static host => host.StopAsync()));
        Phase("complete");
    }

    private static async Task<IList<QueueData>> WaitForQueueCountAsync(
        IDatabaseService database,
        string key,
        int expectedCount,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(DefaultTimeout);
        while (true)
        {
            var items = await database.ListCountElementAsync(key, [CountType.Available]);
            if (items.Count == expectedCount)
                return items;

            await Task.Delay(25, timeout.Token);
        }
    }

    private static async Task WaitForMembershipCountAsync(
        IRaftCluster cluster,
        int expectedCount,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(DefaultTimeout);
        while (cluster.Members.Count != expectedCount)
            await Task.Delay(25, timeout.Token);
    }

    private static async Task WaitForValueAsync(
        IDatabaseService database,
        string key,
        string expectedValue,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(DefaultTimeout);
        while (true)
        {
            var value = await database.GetAsync(key);
            if (value is not null && Encoding.UTF8.GetString(value) == expectedValue)
                return;

            await Task.Delay(25, timeout.Token);
        }
    }

    private sealed class IncompatibleCommandLogEntry(long term, int commandId, byte[] payload) : IRaftLogEntry
    {
        public long Term => term;
        public int? CommandId => commandId;
        public bool IsConfiguration => false;
        public bool IsSnapshot => false;
        public bool IsReusable => true;
        public long? Length => payload.LongLength;

        public ValueTask WriteToAsync<TWriter>(TWriter writer, CancellationToken token)
            where TWriter : notnull, IAsyncBinaryWriter
            => writer.Invoke(payload, token);
    }
}
