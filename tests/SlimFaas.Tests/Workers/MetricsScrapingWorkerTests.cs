using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using SlimData;
using SlimData.Commands;
using SlimFaas;
using SlimFaas.Database;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using SlimFaas.Workers;
using Xunit;

namespace SlimFaas.Tests.Workers
{
    public class MetricsScrapingWorkerTests
    {
        // --- Fakes pour les nouvelles dépendances ---

        private sealed class TestRequestedMetricsRegistry : IRequestedMetricsRegistry
        {
            private readonly HashSet<string> _names;

            public TestRequestedMetricsRegistry(params string[] names)
            {
                _names = new HashSet<string>(names, StringComparer.Ordinal);
            }

            public void RegisterFromQuery(string promql) { /* no-op pour les tests */ }

            public bool IsRequestedKey(string metricKey)
            {
                var brace = metricKey.IndexOf('{');
                return _names.Contains(brace < 0 ? metricKey : metricKey[..brace]);
            }

            public IReadOnlyCollection<string> GetRequestedMetricNames() => _names;
        }

        private sealed class TestMetricsScrapingGuard : IMetricsScrapingGuard
        {
            public bool IsEnabled { get; set; }

            public void EnablePromql() => IsEnabled = true;
        }

        private sealed class TestMasterService : IMasterService
        {
            private volatile bool _isMaster;

            public bool IsMaster
            {
                get => _isMaster;
                set => _isMaster = value;
            }
        }

        private sealed class InMemoryDatabaseService : IDatabaseService
        {
            private readonly ConcurrentDictionary<string, byte[]> _storage = new(StringComparer.Ordinal);
            private readonly ConcurrentDictionary<string, int> _getCounts = new(StringComparer.Ordinal);
            private readonly ConcurrentDictionary<string, int> _setCounts = new(StringComparer.Ordinal);

            public Task<KeyValueCommandResult> SetAsync(
                string key,
                byte[]? value = null,
                long? timeToLiveSeconds = null,
                KeyValueOperation operation = KeyValueOperation.Set,
                long integerDelta = 0,
                decimal floatDelta = 0)
            {
                var result = new KeyValueCommandResult();
                var bytes = value ?? Array.Empty<byte>();
                _storage[key] = bytes;
                _setCounts.AddOrUpdate(key, 1, static (_, count) => count + 1);
                result.SetApplied(bytes);
                return Task.FromResult(result);
            }

            public Task HashSetAsync(string key, IDictionary<string, byte[]> values, long? timeToLiveSeconds = null) => throw new NotImplementedException();

            public Task HashSetDeleteAsync(string key, string dictionaryKey = "") => throw new NotImplementedException();

            public Task<IDictionary<string, byte[]>> HashGetAllAsync(string key) => throw new NotImplementedException();

            public Task<string> ListLeftPushAsync(string key, byte[] field, RetryInformation retryInformation, string? newElementId = null) => throw new NotImplementedException();

            public Task<IList<QueueData>?> ListRightPopAsync(string key, string transactionId, int count = 1, IList<string>? reservedIps = null) => throw new NotImplementedException();

            public Task<IList<QueueData>> ListCountElementAsync(string key, IList<CountType> countTypes, int maximum = Int32.MaxValue) => throw new NotImplementedException();

            public Task ListCallbackAsync(string key, ListQueueItemStatus queueItemStatus) => throw new NotImplementedException();

            public Task DeleteAsync(string key) => throw new NotImplementedException();

            public Task<byte[]?> GetAsync(string key)
            {
                _getCounts.AddOrUpdate(key, 1, static (_, count) => count + 1);
                _storage.TryGetValue(key, out var value);
                return Task.FromResult<byte[]?>(value?.ToArray());
            }

            public bool TryGetRaw(string key, out byte[] value)
            {
                if (_storage.TryGetValue(key, out var stored))
                {
                    value = stored;
                    return true;
                }

                value = [];
                return false;
            }

            public int GetCount(string key)
                => _getCounts.TryGetValue(key, out var count) ? count : 0;

            public int SetCount(string key)
                => _setCounts.TryGetValue(key, out var count) ? count : 0;
        }

        // --- Helpers de construction ---

        private static PodInformation Pod(string name, string ip, string deploymentName, IDictionary<string, string> anns)
            => new PodInformation(
                    Name: name,
                    Started: true,
                    Ready: true,
                    Ip: ip,
                    DeploymentName: deploymentName,
                    Ports: new List<int> { 5000 },
                    ResourceVersion: "1")
            { Annotations = anns };

        private static IDictionary<string, string> PromAnns(
            string scrape = "true",
            string port = "5000",
            string path = "/metrics",
            string? scheme = null)
        {
            var d = new Dictionary<string, string>
            {
                ["prometheus.io/scrape"] = scrape,
                ["prometheus.io/port"] = port,
                ["prometheus.io/path"] = path
            };
            if (!string.IsNullOrWhiteSpace(scheme))
                d["prometheus.io/scheme"] = scheme!;
            return d;
        }

        private static DeploymentsInformations BuildDeploymentsForScrape()
        {
            var depPods = new List<PodInformation>
            {
                Pod("dep-a-p1", "10.1.0.1", "dep-a", PromAnns(port:"5001")),
                Pod("dep-a-p2", "10.1.0.2", "dep-a", PromAnns(port:"5002"))
            };

            var depA = new DeploymentInformation(
                Deployment: "dep-a",
                Namespace: "ns",
                Pods: depPods,
                Configuration: new SlimFaasConfiguration(),
                Replicas: 2,
                ReplicasAtStart: 1,
                ReplicasMin: 0,
                TimeoutSecondBeforeSetReplicasMin: 300,
                NumberParallelRequest: 1,
                ReplicasStartAsSoonAsOneFunctionRetrieveARequest: false,
                PodType: PodType.Deployment,
                DependsOn: new List<string>(),
                Schedule: new ScheduleConfig(),
                SubscribeEvents: new List<SubscribeEvent>(),
                Visibility: FunctionVisibility.Public,
                PathsStartWithVisibility: new List<PathVisibility>(),
                ResourceVersion: "1",
                EndpointReady: true,
                Trust: FunctionTrust.Trusted
            );

            // SlimFaas pods used by the deployment model.
            var slimfaasPods = new List<PodInformation>
            {
                new PodInformation("slimfaas-0", true, true, "10.9.0.1", "slimfaas", new List<int>{2112}, "1"),
                new PodInformation("slimfaas-1", true, true, "10.9.0.2", "slimfaas", new List<int>{2112}, "1"),
            };

            var slimfaas = new SlimFaasDeploymentInformation(2, slimfaasPods);

            return new DeploymentsInformations(
                Functions: new List<DeploymentInformation> { depA },
                SlimFaas: slimfaas,
                Pods: new List<PodInformation>());
        }

        private sealed class MapHttpHandler : HttpMessageHandler
        {
            private readonly ConcurrentDictionary<string, (HttpStatusCode code, string body)> _map;

            public MapHttpHandler(IEnumerable<(string url, HttpStatusCode code, string body)> entries)
            {
                _map = new ConcurrentDictionary<string, (HttpStatusCode, string)>(
                    entries.ToDictionary(e => e.url, e => (e.code, e.body)));
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.ToString();
                if (_map.TryGetValue(url, out var res))
                {
                    var msg = new HttpResponseMessage(res.code);
                    msg.Content = new StringContent(res.body, Encoding.UTF8, "text/plain");
                    return Task.FromResult(msg);
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("", Encoding.UTF8, "text/plain")
                });
            }
        }

        private sealed class DelegateHttpHandler(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
                => send(request, cancellationToken);
        }

        private sealed class NonSeekableChunkedStream(byte[] content, int maxChunkSize) : Stream
        {
            private int _position;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = Math.Min(Math.Min(count, maxChunkSize), content.Length - _position);
                if (read <= 0)
                    return 0;
                content.AsSpan(_position, read).CopyTo(buffer.AsSpan(offset, read));
                _position += read;
                return read;
            }

            public override ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = Math.Min(Math.Min(buffer.Length, maxChunkSize), content.Length - _position);
                if (read <= 0)
                    return ValueTask.FromResult(0);
                content.AsMemory(_position, read).CopyTo(buffer);
                _position += read;
                return ValueTask.FromResult(read);
            }

            public override void Flush() => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private static InMemoryMetricsStore CreateStore(
            out TestRequestedMetricsRegistry registry,
            params string[] requestedMetricNames)
        {
            registry = new TestRequestedMetricsRegistry(requestedMetricNames);
            return new InMemoryMetricsStore(registry, retentionSeconds: 3600);
        }

        private static MetricsScrapingWorker NewWorker(
            DeploymentsInformations deployments,
            HttpClient httpClient,
            bool isMaster,
            InMemoryMetricsStore store,
            IRequestedMetricsRegistry requestedMetricsRegistry,
            InMemoryDatabaseService? database = null,
            bool scrapingEnabled = true,
            int delayMs = 10_000,
            MetricsScrapingOptions? metricsScrapingOptions = null,
            IMasterService? masterService = null,
            ExternalMetricsSourceStore? externalSources = null, AdmissionState? admission = null,
            DotNext.Net.Cluster.Consensus.Raft.IRaftCluster? cluster = null) // le scraping se fait avant le premier Delay
        {
            // IReplicasService
            var replicas = new Mock<IReplicasService>();
            replicas.SetupGet(r => r.Deployments).Returns(deployments);

            // IHttpClientFactory
            var httpFactory = new Mock<IHttpClientFactory>();
            httpFactory
                .Setup(f => f.CreateClient(It.IsAny<string>()))
                .Returns(httpClient);

            // ISlimDataStatus
            var status = new Mock<ISlimDataStatus>();
            status.Setup(s => s.WaitForReadyAsync()).Returns(Task.CompletedTask);

            // IMetricsScrapingGuard : on force IsEnabled=true pour les tests (pas de ScaleConfig).
            var guard = new TestMetricsScrapingGuard { IsEnabled = scrapingEnabled };

            // ILogger
            var logger = Mock.Of<ILogger<MetricsScrapingWorker>>();

            var db = database ?? new InMemoryDatabaseService();

            // IOptions<SlimFaasOptions>
            var slimFaasOptions = Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions
            {
                Namespace = "ns",
                BaseSlimDataUrl = "http://{pod_name}.{service_name}.{namespace}.svc:3262",
                MetricsScraping = metricsScrapingOptions ?? new MetricsScrapingOptions()
            });

            return new MetricsScrapingWorker(
                replicasService: replicas.Object,
                masterService: masterService ?? new TestMasterService { IsMaster = isMaster },
                httpClientFactory: httpFactory.Object,
                metricsStore: store,
                databaseService: db,
                slimDataStatus: status.Object,
                scrapingGuard: guard,
                requestedMetricsRegistry: requestedMetricsRegistry,
                logger: logger,
                slimFaasOptions: slimFaasOptions,
                delay: delayMs,
                externalSources: externalSources, admission: admission, cluster: cluster
            );
        }

        [Theory]
        [InlineData("slots{worker=\"a\",worker=\"b\"} 10", 0, 0)]
        [InlineData("depth{x=\"a\",worker=\"a\", worker = \"b\"} 10", 0, 7)]
        [InlineData("latency NaN", 7, 7)]
        [InlineData("depth{worker=b} 9", 0, 7)]
        [InlineData("depth{worker=\"b\" other=\"a\"} 9", 0, 7)]
        [InlineData("depth{worker=\"b\\q\"} 9", 0, 7)]
        [InlineData("depth{worker=\"a\"} NaN", 0, 7)]
        [InlineData("slots{worker=\"a\"} NaN", 0, 0)]
        public async Task Invalid_families_only_block_the_consumers_that_require_them(string invalid, int sync, int queued)
        {
            var a = BuildDeploymentsForScrape().Functions[0];
            var pod = a.Pods[0] with { Uid = "A" };
            a = a with { Pods = [pod], Replicas = 1, NumberParallelRequestPerPod = 10, Admission = new()
            {
                Sync = new(AdmissionMode.Strict), Shared = new()
                {
                    MaxConcurrencyQuery = "max(slots)", Rules = [new("max(depth)", 5, 1)]
                }
            } };
            var state = new AdmissionState();
            var store = CreateStore(out var registry, "slots", "depth", "latency");
            using var http = new HttpClient(new DelegateHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("slots 7\ndepth 0\n" + invalid + "\n") })));
            using var worker = NewWorker(new([a], new(1, []), []), http, true, store, registry,
                scrapingEnabled: false, admission: state);
            await RunUntilAndStopAsync(worker, () => state.Sample(a.Deployment, "A") is not null, TimeSpan.FromSeconds(5));
            Assert.Equal(sync, state.Limit(a, pod, false, out _));
            Assert.Equal(queued, state.Limit(a, pod, true, out _));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task One_fetch_serves_a_live_pod_and_an_external_trigger_on_a_sleeping_function(
            bool invalidCapacity, bool slow)
        {
            var a = BuildDeploymentsForScrape().Functions[0];
            var pod = a.Pods[0] with { Uid = "A" };
            a = a with { Pods = [pod], Replicas = 1, Admission = new()
            {
                Sync = new(AdmissionMode.Local), Shared = new()
                {
                    MaxConcurrencyQuery = "max(slots)", ScrapeMs = slow ? new(250, 250, 250) : new()
                }
            } };
            string url = Assert.Single(pod.GetMetricsTargets());
            var config = new ScaleConfig
            {
                ScaleFromZero = true, ReplicaMax = 10, Sources = [new("jobs", url)],
                Triggers = [new(Query: "max(backlog)", Threshold: 10, Source: "jobs")]
            };
            var b = new DeploymentInformation("sleeping", "ns", [], new(), 0, Scale: config);
            var health = new ExternalMetricsSourceStore();
            var source = ExternalMetricsSource.Resolve("ns", b.Deployment, config, "jobs")!;
            int reads = 0;
            using var http = new HttpClient(new DelegateHttpHandler(async (_, token) =>
            {
                int read = Interlocked.Increment(ref reads);
                if (slow) await Task.Delay(350, token);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"slots {(invalidCapacity ? "NaN" : "7")}\nbacklog {(read >= 3 ? "NaN" : "20")}\n")
                };
            }));
            var state = new AdmissionState();
            var registry = new TestRequestedMetricsRegistry(["slots", "backlog"]);
            var store = new InMemoryMetricsStore(registry, maxSeries: 1);
            using var worker = NewWorker(new([a, b], new(1, []), []), http, true, store, registry,
                externalSources: health, scrapingEnabled: false, admission: state,
                delayMs: invalidCapacity ? 300 : 10000, metricsScrapingOptions: new() { RequestTimeoutSeconds = 2 });
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(() => health.Get(source.Identity).State == ScalerState.Valid, TimeSpan.FromSeconds(5));
                Assert.Equal(1, reads);
                if (slow) Assert.Null(state.Sample(a.Deployment, "A"));
                else Assert.Equal(invalidCapacity ? 0 : 7, state.Limit(a, pod, false, out _));
                if (invalidCapacity)
                {
                    health.Reset();
                    await WaitUntilAsync(() => health.Get(source.Identity).State == ScalerState.Valid,
                        TimeSpan.FromSeconds(3));
                    Assert.Equal(2, reads);
                }
                var engine = new AutoScaler(new PrometheusScalerProvider(new PromQlMiniEvaluator(store), health),
                    new InMemoryAutoScalerStore());
                long time = health.Get(source.Identity).LastSuccess;
                var evaluation = await engine.EvaluateAsync(b, time, externalOnly: true);
                Assert.True(engine.ComputeDesiredReplicas(b, time, evaluation) > 0);
                if (invalidCapacity)
                    await WaitUntilAsync(() => health.Get(source.Identity).State == ScalerState.InvalidMetric,
                        TimeSpan.FromSeconds(3));
            }
            finally { await worker.StopAsync(CancellationToken.None); }
        }

        [Fact]
        public async Task Shared_local_history_accepts_a_slow_read_without_publishing_late_admission()
        {
            var a = BuildDeploymentsForScrape().Functions[0];
            var pod = a.Pods[0] with { Uid = "A" };
            a = a with { Pods = [pod], Replicas = 1, Admission = new()
            {
                Sync = new(AdmissionMode.Local), Shared = new() { MaxConcurrencyQuery = "max(slots)", ScrapeMs = new(250, 250, 250) }
            }, Scale = new() { Triggers = [new(Query: "max(backlog)", Threshold: 10)] } };
            int reads = 0;
            using var http = new HttpClient(new DelegateHttpHandler(async (_, token) =>
            {
                Interlocked.Increment(ref reads);
                await Task.Delay(350, token);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("slots 7\nbacklog 20\n") };
            }));
            var state = new AdmissionState();
            var registry = new TestRequestedMetricsRegistry(["slots", "backlog"]);
            var store = new InMemoryMetricsStore(registry, maxSeries: 1);
            using var worker = NewWorker(new([a], new(1, []), []), http, true, store, registry,
                scrapingEnabled: false, admission: state, metricsScrapingOptions: new() { RequestTimeoutSeconds = 2 });
            await RunUntilAndStopAsync(worker, () => store.LatestTimestamp is not null, TimeSpan.FromSeconds(4));
            Assert.Equal(1, reads);
            Assert.Null(state.Sample(a.Deployment, "A"));
            Assert.Equal(20, new PromQlMiniEvaluator(store).Evaluate("max(backlog)", store.LatestTimestamp, a.Deployment));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Published_capacity_is_invalid_on_both_gateways_after_the_endpoint_changes(bool remove)
        {
            var a = BuildDeploymentsForScrape().Functions[0];
            var pod = a.Pods[0] with { Uid = "A", Annotations = PromAnns(path: "/old") };
            a = a with { Pods = [pod], Replicas = 1, Admission = new()
            {
                Sync = new(AdmissionMode.Strict), Shared = new() { MaxConcurrencyQuery = "max(slots)" }
            } };
            var leader = new AdmissionState();
            var follower = new AdmissionState();
            var store = CreateStore(out var registry, "slots");
            var snapshot = new DeploymentsInformations([a], new(1, []), []);
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var http = new HttpClient(new DelegateHttpHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/new")
                {
                    failed.TrySetResult();
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("slots 7\n") });
            }));
            using var worker = NewWorker(snapshot, http, true, store, registry, scrapingEnabled: false, admission: leader);
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(() => leader.Limit(a, pod, false, out _) == 7, TimeSpan.FromSeconds(3));
                var old = leader.Sample(a.Deployment, "A")!;
                Assert.True(follower.Publish(old));
                Assert.Equal(7, follower.Limit(a, pod, false, out _));
                var changed = pod with { Annotations = remove ? null : PromAnns(path: "/new") };
                var updated = a with { Pods = [changed] };
                snapshot.Functions[0] = updated;
                if (!remove) await failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
                foreach (var state in new[] { leader, follower })
                {
                    Assert.Equal(0, state.Limit(updated, changed, false, out _));
                    state.Retain(snapshot, 0, "leader");
                    Assert.Null(state.Sample(a.Deployment, "A"));
                    state.Publish(old);
                    Assert.Equal(0, state.Limit(updated, changed, false, out _));
                    if (remove) continue;
                    state.Publish(old with { Sequence = old.Sequence + 1, MetricsUrl = changed.MetricsTarget(), Capacity = 3 });
                    Assert.Equal(3, state.Limit(updated, changed, false, out _));
                }
            }
            finally { await worker.StopAsync(CancellationToken.None); }
        }

        [Fact]
        public async Task Late_result_from_a_replaced_path_cannot_reopen_admission_for_the_same_pod()
        {
            var a = BuildDeploymentsForScrape().Functions[0];
            var pod = a.Pods[0] with { Uid = "A", Annotations = PromAnns(path: "/old") };
            a = a with { Pods = [pod], Replicas = 1, Admission = new()
            {
                Sync = new(AdmissionMode.Local), Shared = new() { MaxConcurrencyQuery = "max(slots)" }
            } };
            var config = new ScaleConfig
            {
                Sources = [new("jobs", Assert.Single(pod.GetMetricsTargets()))],
                Triggers = [new(Query: "max(backlog)", Threshold: 10, Source: "jobs")]
            };
            var b = new DeploymentInformation("sleeping", "ns", [], new(), 0, Scale: config);
            var source = ExternalMetricsSource.Resolve("ns", b.Deployment, config, "jobs")!;
            var health = new ExternalMetricsSourceStore();
            var state = new AdmissionState();
            var store = CreateStore(out var registry, "slots", "backlog");
            var snapshot = new DeploymentsInformations([a, b], new(1, []), []);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayed = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var http = new HttpClient(new DelegateHttpHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/new")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("slots 0\n") });
                started.TrySetResult();
                return delayed.Task;
            }));
            using var worker = NewWorker(snapshot, http, true, store, registry, externalSources: health,
                scrapingEnabled: false, admission: state, delayMs: 10000);
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                snapshot.Functions[0] = a with { Pods = [pod with { Annotations = PromAnns(path: "/new") }] };
                await WaitUntilAsync(() => state.Sample(a.Deployment, "A")?.Capacity == 0, TimeSpan.FromSeconds(3));
                delayed.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("slots 7\nbacklog 20\n") });
                // The still-live external consumer confirms that /old finished parsing.
                await WaitUntilAsync(() => health.Get(source.Identity).State == ScalerState.Valid, TimeSpan.FromSeconds(3));
                Assert.Equal(0, state.Sample(a.Deployment, "A")!.Capacity);
            }
            finally
            {
                delayed.TrySetCanceled();
                await worker.StopAsync(CancellationToken.None);
            }
        }

        [Fact]
        public async Task Fixed_shared_scrape_selects_only_the_two_consumers_and_separates_history()
        {
            var a = BuildDeploymentsForScrape().Functions[0];
            var pod = a.Pods[0];
            a = a with { Pods = [pod], Replicas = 1, Scale = new() { Triggers = [new(Query: "max(slots)", Threshold: 1)] } };
            string url = Assert.Single(pod.GetMetricsTargets());
            var config = new ScaleConfig
            {
                Sources = [new("jobs", url)], Triggers = [new(Query: "max(backlog)", Threshold: 10, Source: "jobs")]
            };
            var b = new DeploymentInformation("sleeping", "ns", [], new(), 0, Scale: config);
            var other = new DeploymentInformation("other", "ns", [Pod("other", "10.1.0.4", "other", PromAnns())],
                new(), 1, Scale: new() { Triggers = [new(Query: "max(latency)", Threshold: 1)] });
            var source = ExternalMetricsSource.Resolve("ns", b.Deployment, config, "jobs")!;
            var health = new ExternalMetricsSourceStore();
            var store = CreateStore(out var registry, "slots", "backlog", "latency");
            int reads = 0;
            using var http = new HttpClient(new DelegateHttpHandler((request, _) =>
            {
                if (request.RequestUri!.AbsoluteUri == url) Interlocked.Increment(ref reads);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("slots 7\nbacklog 20\nlatency 1\n") });
            }));
            using var worker = NewWorker(new([a, b, other], new(1, []), []), http, true, store, registry, delayMs: 10000,
                scrapingEnabled: false, externalSources: health, metricsScrapingOptions: new() { MaxSelectedSeriesPerTarget = 2 });
            await RunUntilAndStopAsync(worker, () => health.Get(source.Identity).State == ScalerState.Valid, TimeSpan.FromSeconds(3));
            Assert.Equal(1, reads);
            var histories = Assert.Single(store.Snapshot()).Value;
            Assert.Equal(["slots"], histories[a.Deployment][pod.Ip].Keys);
            Assert.Equal(["backlog"], histories[source.Identity][pod.Ip].Keys);
        }

        [Fact]
        public async Task A_debug_query_adds_workers_only_to_the_requested_named_source_without_admission()
        {
            const string url = "http://exporter:9090/metrics";
            var config = new ScaleConfig
            {
                Sources = [new("jobs", url)], Triggers = [new(Query: "max(backlog)", Threshold: 10, Source: "jobs")]
            };
            var function = new DeploymentInformation("sleeping", "ns", [], new(), 0, Scale: config);
            var source = ExternalMetricsSource.Resolve("ns", function.Deployment, config, "jobs")!;
            var registry = new RequestedMetricsRegistry();
            registry.RegisterFromQuery("max(backlog)");
            registry.RegisterExternalDebugQuery(source.Identity, "max(workers)");
            Assert.Empty(registry.DebugMetrics("other"));
            Assert.DoesNotContain("workers", registry.GetRequestedMetricNames());
            var health = new ExternalMetricsSourceStore();
            var store = new InMemoryMetricsStore(registry);
            using var http = new HttpClient(new MapHttpHandler([(url, HttpStatusCode.OK,
                "backlog 20\nworkers{zone=\"a\"} 8\nworkers{zone=\"b\"} 4\n")]));
            using var worker = NewWorker(new([function], new(1, []), []), http, true, store, registry, externalSources: health);
            await RunUntilAndStopAsync(worker, () => health.Get(source.Identity).State == ScalerState.Valid, TimeSpan.FromSeconds(4));
            var provider = new PrometheusScalerProvider(new PromQlMiniEvaluator(store), health);
            var result = await provider.GetAsync(new("ns", function.Deployment, config,
                new(Query: "max(workers)", Source: "jobs"), health.Get(source.Identity).LastSuccess), CancellationToken.None);
            Assert.Equal(ScalerState.Valid, result.State);
            Assert.Equal(8, result.Value);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task Obsolete_shared_read_cannot_replace_the_new_value_or_health(bool disable, bool failure)
        {
            var a = BuildDeploymentsForScrape().Functions[0];
            var pod = a.Pods[0] with { Uid = "A" };
            a = a with { Pods = [pod], Replicas = 1, Admission = new()
            {
                Sync = new(AdmissionMode.Local), Shared = new() { MaxConcurrencyQuery = "max(slots)" }
            } };
            var config = new ScaleConfig
            {
                Sources = [new("jobs", Assert.Single(pod.GetMetricsTargets()))],
                Triggers = [new(Query: "max(backlog)", Threshold: 10, Source: "jobs")]
            };
            var b = new DeploymentInformation("sleeping", "ns", [], new(), 0, Scale: config);
            var source = ExternalMetricsSource.Resolve("ns", b.Deployment, config, "jobs")!;
            var health = new ExternalMetricsSourceStore();
            var store = CreateStore(out var registry, "slots", "backlog");
            var snapshot = new DeploymentsInformations([a, b], new(1, []), []);
            long term = 1;
            var cluster = new Mock<DotNext.Net.Cluster.Consensus.Raft.IRaftCluster>();
            cluster.SetupGet(c => c.AuditTrail.Term).Returns(() => Interlocked.Read(ref term));
            int reads = 0;
            var delayed = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var http = new HttpClient(new DelegateHttpHandler(async (_, token) =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    using var registration = token.Register(() => retired.TrySetResult());
                    return await delayed.Task;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("slots 7\nbacklog 20\n") };
            }));
            // Disabling admission can restore the normal interval before the first
            // cycle goes to sleep. Keep that interval within the test deadline.
            using var worker = NewWorker(snapshot, http, true, store, registry, externalSources: health,
                scrapingEnabled: false, delayMs: 1000, admission: new(), cluster: cluster.Object);
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(() => Volatile.Read(ref reads) == 1, TimeSpan.FromSeconds(3));
                if (disable) snapshot.Functions[0] = a with { Admission = null };
                else Interlocked.Increment(ref term);
                await retired.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await WaitUntilAsync(() => health.Get(source.Identity).State == ScalerState.Valid, TimeSpan.FromSeconds(3));
                delayed.SetResult(new HttpResponseMessage(failure ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                    { Content = new StringContent("slots 1\nbacklog 0\n") });
                await Task.Delay(100);
                var provider = new PrometheusScalerProvider(new PromQlMiniEvaluator(store), health);
                var result = await provider.GetAsync(new("ns", b.Deployment, config, config.Triggers[0],
                    health.Get(source.Identity).LastSuccess), CancellationToken.None);
                Assert.Equal(ScalerState.Valid, result.State);
                Assert.Equal(20, result.Value);
            }
            finally
            {
                delayed.TrySetCanceled();
                await worker.StopAsync(CancellationToken.None);
            }
        }

        [Theory]
        [InlineData("latency", 7)]
        [InlineData("slots", 0)]
        public async Task Series_limit_only_counts_families_selected_on_this_target(string family, int expected)
        {
            var a = BuildDeploymentsForScrape().Functions[0];
            var pod = a.Pods[0] with { Uid = "A" };
            a = a with { Pods = [pod], Replicas = 1, Admission = new()
            {
                Sync = new(AdmissionMode.Local), Shared = new() { MaxConcurrencyQuery = "max(slots)" }
            } };
            var b = a with
            {
                Deployment = "dep-b", Pods = [Pod("b", "10.1.0.3", "dep-b", PromAnns())],
                Admission = new() { Sync = new(AdmissionMode.Local), Shared = new() { MaxConcurrencyQuery = "max(latency)" } }
            };
            var state = new AdmissionState();
            var store = CreateStore(out var registry, "slots", "latency");
            using var http = new HttpClient(new DelegateHttpHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("slots 7\n" + family + "{id=\"a\"} 1\n" + family + "{id=\"b\"} 2\n")
                })));
            using var worker = NewWorker(new([a, b], new(1, []), []), http, true, store, registry,
                scrapingEnabled: false, admission: state, metricsScrapingOptions: new() { MaxSelectedSeriesPerTarget = 2 });
            await RunUntilAndStopAsync(worker, () => state.Sample(a.Deployment, "A") is not null, TimeSpan.FromSeconds(5));
            Assert.Equal(expected, state.Limit(a, pod, false, out _));
        }

        [Fact]
        public async Task Admission_pressure_keeps_the_shared_queue_and_regular_autoscaler_targets_due()
        {
            const string metric = "slimfaas_function_queue_ready_items";
            var a = BuildDeploymentsForScrape().Functions[0] with
            {
                Admission = new()
                {
                    Sync = new(AdmissionMode.Local),
                    Shared = new() { MaxConcurrencyQuery = "max(limit)", ScrapeMs = new(50, 50, 50) }
                }
            };
            var b = a with
            {
                Deployment = "dep-b", Admission = null, Pods = [Pod("b", "10.1.0.3", "dep-b", PromAnns())],
                Scale = new() { Triggers = [new(Query: "max(" + metric + ")", Threshold: 1)] }
            };
            var gateway = Pod("slimfaas-0", "10.9.0.1", "slimfaas", PromAnns());
            var deployments = new DeploymentsInformations([a, b], new(1, [gateway]), []);
            var seen = new ConcurrentDictionary<string, int>();
            using var client = new HttpClient(new DelegateHttpHandler(async (message, token) =>
            {
                await Task.Delay(100, token);
                seen.AddOrUpdate(message.RequestUri!.Host, 1, (_, count) => count + 1);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("limit 1\n" + metric + " 1\n")
                };
            }));
            var store = CreateStore(out var registry, "limit", metric);
            using var worker = NewWorker(deployments, client, true, store, registry, scrapingEnabled: false,
                metricsScrapingOptions: new() { MaxConcurrentTargets = 1 }, admission: new());
            await RunUntilAndStopAsync(worker, () => seen.Count == 4, TimeSpan.FromSeconds(5));
            Assert.Contains("10.9.0.1", seen.Keys);
            Assert.Contains("10.1.0.3", seen.Keys);
        }

        private static async Task StartRunOnceAndStopAsync(BackgroundService svc, int settleMs = 250)
        {
            await svc.StartAsync(CancellationToken.None);
            await Task.Delay(settleMs);
            await svc.StopAsync(CancellationToken.None);
        }

        private static async Task RunUntilAndStopAsync(
            BackgroundService svc,
            Func<bool> condition,
            TimeSpan timeout)
        {
            await svc.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(condition, timeout);
            }
            finally
            {
                await svc.StopAsync(CancellationToken.None);
            }
        }

        private static async Task WaitUntilAsync(
            Func<bool> condition,
            TimeSpan timeout)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            while (!condition())
            {
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new TimeoutException("The expected worker condition was not reached.");

                await Task.Delay(20);
            }
        }

        [Fact]
        public async Task ExternalExporterScrapesWithoutFunctionPodsAndDrivesWakeAndSleep()
        {
            var config = new ScaleConfig
            {
                ScaleFromZero = true,
                ReplicaMax = 20,
                Sources = [new("jobs", "http://exporter:9090/metrics")],
                Triggers = [new(Query: "sum(metric_one)", Threshold: 10, Source: "jobs"),
                    new(Query: "max(metric_one)", Threshold: 10, Source: "jobs")],
                Behavior = new()
                {
                    ScaleUp = new() { Policies = [new(ScalePolicyType.Pods, 20, 0)] },
                    ScaleDown = new() { Policies = [new(ScalePolicyType.Pods, 20, 0)] }
                }
            };
            var function = new DeploymentInformation("worker", "ns", [], new(), 0, Scale: config);
            var deployments = new DeploymentsInformations([function], new(1, []), []);
            var store = CreateStore(out var registry, "metric_one");
            var health = new ExternalMetricsSourceStore();
            var source = ExternalMetricsSource.Resolve("ns", "worker", config, "jobs")!;
            var provider = new PrometheusScalerProvider(new PromQlMiniEvaluator(store), health);
            var engine = new AutoScaler(provider, new InMemoryAutoScalerStore());
            var requestCount = 0;
            using var http = new HttpClient(new DelegateHttpHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("metric_one 73\n") });
            }));
            using var worker = NewWorker(deployments, http, true, store, registry, externalSources: health,
                scrapingEnabled: false);
            await RunUntilAndStopAsync(worker, () => health.Get(source.Identity).State == ScalerState.Valid,
                TimeSpan.FromSeconds(5));
            Assert.Equal(1, requestCount); // both triggers share one scrape
            var wakeTime = health.Get(source.Identity).LastSuccess;
            var evaluation = await engine.EvaluateAsync(function, wakeTime, externalOnly: true);
            Assert.Equal(8, engine.ComputeDesiredReplicas(function, wakeTime, evaluation));

            using var emptyHttp = new HttpClient(new MapHttpHandler([(source.Url, HttpStatusCode.OK, "metric_one 0\n")]));
            using var drainedWorker = NewWorker(deployments, emptyHttp, true, store, registry, externalSources: health,
                scrapingEnabled: false);
            // Wait for this worker to publish its own scrape before evaluating the drained queue.
            health.Reset();
            await RunUntilAndStopAsync(drainedWorker, () => health.Get(source.Identity).State == ScalerState.Valid,
                TimeSpan.FromSeconds(5));
            var drainTime = health.Get(source.Identity).LastSuccess;
            var awakeFunction = function with { Replicas = 8 };
            evaluation = await engine.EvaluateAsync(awakeFunction, drainTime);
            Assert.All(evaluation.Triggers, trigger =>
            {
                Assert.Equal(ScalerState.Valid, trigger.Result.State);
                Assert.Equal(0, trigger.Result.Value);
            });
            Assert.Equal(0, engine.ComputeDesiredReplicas(awakeFunction, drainTime, evaluation));
        }

        [Theory]
        [InlineData(200, "")]
        [InlineData(200, "<html>unavailable</html>")]
        [InlineData(200, "metric_one NaN")]
        [InlineData(503, "metric_one 0")]
        public async Task FailedExternalScrapeDoesNotExposeOldZero(int statusCode, string body)
        {
            var config = new ScaleConfig
            {
                Sources = [new("jobs", "http://exporter:9090/metrics")],
                Triggers = [new(Query: "metric_one", Threshold: 10, Source: "jobs")]
            };
            var function = new DeploymentInformation("worker", "ns", [], new(), 8, Scale: config);
            var store = CreateStore(out var registry, "metric_one");
            var health = new ExternalMetricsSourceStore();
            var source = ExternalMetricsSource.Resolve("ns", "worker", config, "jobs")!;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            store.Add(now, source.Identity, "exporter", new Dictionary<string, double> { ["metric_one"] = 0 });
            // Availability differs by failure type; the HTTP handler must actually have completed.
            var expected = statusCode == 200 ? ScalerState.InvalidMetric : ScalerState.Unavailable;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var observedHttp = new HttpClient(new DelegateHttpHandler((_, _) =>
            {
                completed.TrySetResult();
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode) { Content = new StringContent(body) });
            }));
            using var observedWorker = NewWorker(new([function], new(1, []), []), observedHttp, true, store, registry, externalSources: health);
            await RunUntilAndStopAsync(observedWorker, () => completed.Task.IsCompleted && health.Get(source.Identity).State == expected,
                TimeSpan.FromSeconds(5));
            var engine = new AutoScaler(new PrometheusScalerProvider(new PromQlMiniEvaluator(store), health), new InMemoryAutoScalerStore());
            var evaluation = await engine.EvaluateAsync(function, now);
            Assert.Equal(8, engine.ComputeDesiredReplicas(function, now, evaluation));
        }

        // --- Tests ---

        [Fact]
        public async Task Leader_Scrapes_And_Stores_Metrics()
        {
            var deployments = BuildDeploymentsForScrape();

            // Cibles construites par MetricsExtensions
            var urls = deployments.GetMetricsTargets();
            var depAUrls = urls["dep-a"].OrderBy(x => x).ToArray();
            Assert.Equal(2, depAUrls.Length);

            // Réponses Prometheus
            var body1 = """
                        # HELP metric_one test
                        metric_one 1
                        metric_two{label="a"} 2.5
                        metric_unrequested 999
                        metric_nan NaN
                        """;

            var body2 = """
                        metric_one 3
                        metric_two{label="a"} 4.5
                        metric_unrequested 999
                        metric_inf +Inf
                        metric_ninf -Inf
                        """;

            var handler = new MapHttpHandler(new[]
            {
                (depAUrls[0], HttpStatusCode.OK, body1),
                (depAUrls[1], HttpStatusCode.OK, body2)
            });
            var http = new HttpClient(handler);

            var store = CreateStore(out var registry, "metric_one", "metric_two");
            var db = new InMemoryDatabaseService();
            var worker = NewWorker(deployments, http, isMaster: true, store: store,
                requestedMetricsRegistry: registry, database: db);

            await StartRunOnceAndStopAsync(worker);

            var snapshot = store.Snapshot();
            Assert.NotEmpty(snapshot);

            // Un seul timestamp attendu pour cette passe
            var (ts, depMap) = snapshot.OrderBy(kv => kv.Key).Last();

            Assert.True(depMap.ContainsKey("dep-a"));
            var podMap = depMap["dep-a"];

            Assert.True(podMap.ContainsKey("10.1.0.1"));
            Assert.True(podMap.ContainsKey("10.1.0.2"));

            var m1 = podMap["10.1.0.1"];
            var m2 = podMap["10.1.0.2"];

            // NaN/Inf ignorés, metrics parsées
            Assert.Equal(2, m1.Count);
            Assert.Equal(2, m2.Count);

            Assert.Equal(1.0, m1["metric_one"], 6);
            Assert.Equal(2.5, m1[@"metric_two{label=""a""}"], 6);

            Assert.Equal(3.0, m2["metric_one"], 6);
            Assert.Equal(4.5, m2[@"metric_two{label=""a""}"], 6);

            // Et le snapshot doit être persisté en base
            Assert.True(db.TryGetRaw("metrics:store", out var bytes));
            Assert.NotNull(bytes);
            Assert.NotEmpty(bytes);
            Assert.True(db.TryGetRaw("metrics:store:version", out var version));
            Assert.Equal(16, version.Length);
        }

        [Fact]
        public async Task Local_Replicas_On_Different_Ports_Remain_Distinct_Series()
        {
            var pods = new List<PodInformation>
            {
                Pod("dep-a-p1", "127.0.0.1", "dep-a", PromAnns(port: "5100")),
                Pod("dep-a-p2", "127.0.0.1", "dep-a", PromAnns(port: "5101"))
            };
            var deployment = new DeploymentInformation(
                "dep-a", "ns", pods, new SlimFaasConfiguration(),
                2, 1, 0, 300, 1, false, PodType.Deployment,
                [], new ScheduleConfig(), [], FunctionVisibility.Public,
                [], "1", true, FunctionTrust.Trusted);
            var deployments = new DeploymentsInformations(
                [deployment],
                new SlimFaasDeploymentInformation(1, []),
                []);
            var urls = deployments.GetMetricsTargets()["dep-a"].OrderBy(x => x).ToArray();
            var handler = new MapHttpHandler(
            [
                (urls[0], HttpStatusCode.OK, "requests_total 10"),
                (urls[1], HttpStatusCode.OK, "requests_total 20")
            ]);
            using var http = new HttpClient(handler);
            var store = CreateStore(out var registry, "requests_total");
            var worker = NewWorker(
                deployments,
                http,
                isMaster: true,
                store,
                registry);

            await StartRunOnceAndStopAsync(worker);

            var podMap = store.Snapshot().Values.Single()["dep-a"];
            Assert.Equal(2, podMap.Count);
            Assert.Equal(10, podMap["127.0.0.1:5100"]["requests_total"]);
            Assert.Equal(20, podMap["127.0.0.1:5101"]["requests_total"]);
        }

        [Fact]
        public async Task Follower_Does_Not_Scrape()
        {
            var deployments = BuildDeploymentsForScrape();

            var handler = new MapHttpHandler(Array.Empty<(string, HttpStatusCode, string)>());
            var http = new HttpClient(handler);

            // Un follower hydrate éventuellement le store, mais ne scrape jamais.
            var store = CreateStore(out var registry, "metric_one");
            var db = new InMemoryDatabaseService();
            var worker = NewWorker(deployments, http, isMaster: false, store: store,
                requestedMetricsRegistry: registry, database: db);

            await StartRunOnceAndStopAsync(worker);

            var snapshot = store.Snapshot();
            Assert.True(snapshot.Count == 0); // rien scrapé et rien à hydrater
        }

        [Fact]
        public async Task Follower_StartsScrapingAfterBecomingLeader()
        {
            var deployments = BuildDeploymentsForScrape();
            var requestCount = 0;
            var handler = new DelegateHttpHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("metric_one 9", Encoding.UTF8, "text/plain")
                });
            });
            using var http = new HttpClient(handler);
            var store = CreateStore(out var registry, "metric_one");
            var persistedStore = CreateStore(out _, "metric_one");
            var persistedTimestamp = DateTimeOffset.UtcNow.AddSeconds(-10).ToUnixTimeSeconds();
            persistedStore.Add(
                persistedTimestamp,
                "dep-a",
                "10.1.0.1",
                new Dictionary<string, double> { ["metric_one"] = 3 });
            var database = new InMemoryDatabaseService();
            await database.SetAsync(
                "metrics:store",
                MemoryPack.MemoryPackSerializer.Serialize(persistedStore.CreateRecord()));
            await database.SetAsync("metrics:store:version", Guid.NewGuid().ToByteArray());
            var master = new TestMasterService();
            var worker = NewWorker(
                deployments,
                http,
                isMaster: false,
                store,
                registry,
                database,
                delayMs: 2_000,
                masterService: master);

            await worker.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(
                    () => store.LatestTimestamp == persistedTimestamp,
                    TimeSpan.FromSeconds(5));
                Assert.Equal(0, Volatile.Read(ref requestCount));

                master.IsMaster = true;
                await WaitUntilAsync(
                    () => Volatile.Read(ref requestCount) > 0 && store.LatestTimestamp > persistedTimestamp,
                    TimeSpan.FromSeconds(5));

                var snapshot = store.Snapshot();
                Assert.Contains(persistedTimestamp, snapshot.Keys);
                Assert.True(snapshot.Count >= 2);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }

        [Fact]
        public async Task Non_Success_Http_Is_Ignored()
        {
            var deployments = BuildDeploymentsForScrape();
            var urls = deployments.GetMetricsTargets()["dep-a"].OrderBy(x => x).ToArray();

            var handler = new MapHttpHandler(new[]
            {
                (urls[0], HttpStatusCode.OK, "metric_ok 123"),
                (urls[1], HttpStatusCode.InternalServerError, "metric_fail 1"),
            });
            var http = new HttpClient(handler);

            var store = CreateStore(out var registry, "metric_ok");
            var db = new InMemoryDatabaseService();
            var worker = NewWorker(deployments, http, isMaster: true, store: store,
                requestedMetricsRegistry: registry, database: db);

            await StartRunOnceAndStopAsync(worker);

            var snapshot = store.Snapshot();
            Assert.NotEmpty(snapshot);
            var depMap = snapshot.Values.Single();

            var podMap = depMap["dep-a"];
            Assert.True(podMap.ContainsKey("10.1.0.1"));
            Assert.False(podMap.ContainsKey("10.1.0.2")); // 500 => ignoré

            var m1 = podMap["10.1.0.1"];
            Assert.Single(m1);
            Assert.Equal(123.0, m1["metric_ok"], 6);
        }

        [Fact]
        public async Task ContentLengthAboveLimitIsRejectedBeforeParsing()
        {
            var deployments = BuildDeploymentsForScrape();
            var handler = new DelegateHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("metric_one 123456789", Encoding.UTF8, "text/plain")
            }));
            using var http = new HttpClient(handler);
            var store = CreateStore(out var registry, "metric_one");
            var options = new MetricsScrapingOptions
            {
                MaxResponseBytes = 8,
                MaxLineBytes = 8,
                MaxSelectedSeriesPerTarget = 10,
                RequestTimeoutSeconds = 10
            };
            var worker = NewWorker(
                deployments,
                http,
                isMaster: true,
                store,
                registry,
                metricsScrapingOptions: options);

            await StartRunOnceAndStopAsync(worker);

            Assert.Empty(store.Snapshot());
        }

        [Fact]
        public async Task ChunkedResponseWithoutContentLengthIsStreamedAndStored()
        {
            var deployments = BuildDeploymentsForScrape();
            var payload = Encoding.UTF8.GetBytes("metric_one{source=\"chunked\"} 7\nmetric_unused 9\n");
            var handler = new DelegateHttpHandler((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new NonSeekableChunkedStream(payload, maxChunkSize: 2))
                };
                Assert.Null(response.Content.Headers.ContentLength);
                return Task.FromResult(response);
            });
            using var http = new HttpClient(handler);
            var store = CreateStore(out var registry, "metric_one");
            var worker = NewWorker(
                deployments,
                http,
                isMaster: true,
                store,
                registry);

            await StartRunOnceAndStopAsync(worker);

            var podMetrics = store.Snapshot().Values.Single()["dep-a"];
            Assert.Equal(2, podMetrics.Count);
            Assert.All(podMetrics.Values, metrics =>
            {
                var metric = Assert.Single(metrics);
                Assert.Equal("metric_one{source=\"chunked\"}", metric.Key);
                Assert.Equal(7, metric.Value);
            });
        }

        [Fact]
        public async Task PerTargetTimeoutCancelsStreamingRequest()
        {
            var deployments = BuildDeploymentsForScrape();
            var cancellations = 0;
            var handler = new DelegateHttpHandler(async (_, cancellationToken) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref cancellations);
                    throw;
                }
            });
            using var http = new HttpClient(handler);
            var store = CreateStore(out var registry, "metric_one");
            var options = new MetricsScrapingOptions
            {
                MaxResponseBytes = 1024,
                MaxLineBytes = 256,
                MaxSelectedSeriesPerTarget = 10,
                RequestTimeoutSeconds = 1
            };
            var worker = NewWorker(
                deployments,
                http,
                isMaster: true,
                store,
                registry,
                metricsScrapingOptions: options);

            await RunUntilAndStopAsync(
                worker,
                () => Volatile.Read(ref cancellations) >= 1,
                TimeSpan.FromSeconds(5));

            Assert.True(cancellations >= 1);
            Assert.Empty(store.Snapshot());
        }

        [Fact]
        public async Task Parse_With_Labels_And_Optional_Timestamp_Works()
        {
            var anns = new Dictionary<string, string> {
                ["prometheus.io/scrape"] = "true",
                ["prometheus.io/port"] = "5000",
                ["prometheus.io/path"] = "/metrics"
            };

            var depPod = new PodInformation("dep-a-p1", true, true, "10.1.0.1", "dep-a", new List<int>{5000}, "1")
            {
                Annotations = anns
            };

            var depA = new DeploymentInformation(
                "dep-a", "ns", new List<PodInformation>{ depPod }, new SlimFaasConfiguration(),
                1, 1, 0, 300, 1, false, PodType.Deployment,
                new List<string>(), new ScheduleConfig(), new List<SubscribeEvent>(), FunctionVisibility.Public,
                new List<PathVisibility>(), "1", true, FunctionTrust.Trusted);

            var deployments = new DeploymentsInformations(
                new List<DeploymentInformation>{ depA },
                new SlimFaasDeploymentInformation(2, new List<PodInformation>{
                    new("slimfaas-0", true, true, "10.9.0.1", "slimfaas", new List<int>{2112}, "1"),
                    new("slimfaas-1", true, true, "10.9.0.2", "slimfaas", new List<int>{2112}, "1"),
                }),
                new List<PodInformation>());

            var urls = deployments.GetMetricsTargets();
            var url = Assert.Single(urls["dep-a"]);

            var body = """
                       # HELP something
                       metric_one 1 1731200000
                       metric_two{label="a"} 2.5
                       """;

            var handler = new MapHttpHandler(new[] { (url, HttpStatusCode.OK, body) });
            var http = new HttpClient(handler);

            var store = CreateStore(out var registry, "metric_one", "metric_two");
            var db = new InMemoryDatabaseService();
            var worker = NewWorker(deployments, http, isMaster: true, store: store,
                requestedMetricsRegistry: registry, database: db);

            await StartRunOnceAndStopAsync(worker);

            var snapshot = store.Snapshot();
            var depMap = snapshot.Values.Single();
            var podMap = depMap["dep-a"];
            var m = podMap["10.1.0.1"];

            Assert.Equal(2, m.Count);
            Assert.Equal(1.0, m["metric_one"], 6);
            Assert.Equal(2.5, m[@"metric_two{label=""a""}"], 6);
        }

        [Fact]
        public async Task Follower_Hydrates_From_Database()
        {
            var deployments = BuildDeploymentsForScrape();

            // 1) Leader: scrape + persist
            var urls = deployments.GetMetricsTargets();
            var depAUrls = urls["dep-a"].OrderBy(x => x).ToArray();

            var body1 = """
                        metric_one 1
                        metric_two{label="a"} 2.5
                        """;

            var body2 = """
                        metric_one 3
                        metric_two{label="a"} 4.5
                        """;

            var handler1 = new MapHttpHandler(new[]
            {
                (depAUrls[0], HttpStatusCode.OK, body1),
                (depAUrls[1], HttpStatusCode.OK, body2)
            });
            var http1 = new HttpClient(handler1);

            var db = new InMemoryDatabaseService();

            var leaderStore = CreateStore(out var leaderRegistry, "metric_one", "metric_two");
            var leaderWorker = NewWorker(
                deployments,
                http1,
                isMaster: true,
                store: leaderStore,
                requestedMetricsRegistry: leaderRegistry,
                database: db);

            await StartRunOnceAndStopAsync(leaderWorker);

            var leaderSnapshot = leaderStore.Snapshot();
            Assert.NotEmpty(leaderSnapshot);
            Assert.True(db.TryGetRaw("metrics:store", out var bytes));
            Assert.NotNull(bytes);
            Assert.NotEmpty(bytes);

            // 2) Follower: do not scrape, hydrate from the persisted backup.
            var handler2 = new MapHttpHandler(Array.Empty<(string, HttpStatusCode, string)>());
            var http2 = new HttpClient(handler2);

            var followerStore = CreateStore(out var followerRegistry, "metric_one", "metric_two");
            var followerWorker = NewWorker(
                deployments,
                http2,
                isMaster: false,
                store: followerStore,
                requestedMetricsRegistry: followerRegistry,
                database: db);

            await StartRunOnceAndStopAsync(followerWorker);

            var followerSnapshot = followerStore.Snapshot();
            Assert.NotEmpty(followerSnapshot);

            // On vérifie qu'il a bien les métriques attendues (hydrate OK)
            var depMap = followerSnapshot.Values.Single();
            var podMap = depMap["dep-a"];

            Assert.True(podMap.ContainsKey("10.1.0.1"));
            Assert.True(podMap.ContainsKey("10.1.0.2"));

            var m1 = podMap["10.1.0.1"];
            var m2 = podMap["10.1.0.2"];

            Assert.Equal(1.0, m1["metric_one"], 6);
            Assert.Equal(2.5, m1[@"metric_two{label=""a""}"], 6);

            Assert.Equal(3.0, m2["metric_one"], 6);
            Assert.Equal(4.5, m2[@"metric_two{label=""a""}"], 6);
        }

        [Fact]
        public async Task Leader_PersistsAtMostOnceWithinThirtySeconds()
        {
            var deployments = BuildDeploymentsForScrape();
            var requestCount = 0;
            var handler = new DelegateHttpHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("metric_one 1", Encoding.UTF8, "text/plain")
                });
            });
            using var http = new HttpClient(handler);
            var store = CreateStore(out var registry, "metric_one");
            var db = new InMemoryDatabaseService();
            var worker = NewWorker(
                deployments,
                http,
                isMaster: true,
                store,
                registry,
                database: db,
                delayMs: 10);

            await RunUntilAndStopAsync(
                worker,
                () => Volatile.Read(ref requestCount) > 2,
                TimeSpan.FromSeconds(5));

            Assert.True(requestCount > 2);
            Assert.Equal(1, db.SetCount("metrics:store"));
            Assert.Equal(1, db.SetCount("metrics:store:version"));
        }

        [Fact]
        public async Task ConfiguredScrapeIntervalControlsLeaderCadence()
        {
            var deployments = BuildDeploymentsForScrape();
            var requestCount = 0;
            var handler = new DelegateHttpHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("metric_one 1", Encoding.UTF8, "text/plain")
                });
            });
            using var http = new HttpClient(handler);
            var store = CreateStore(out var registry, "metric_one");
            var options = new MetricsScrapingOptions
            {
                ScrapeIntervalMilliseconds = 25
            };
            var worker = NewWorker(
                deployments,
                http,
                isMaster: true,
                store,
                registry,
                delayMs: 0,
                metricsScrapingOptions: options);

            await RunUntilAndStopAsync(
                worker,
                () => Volatile.Read(ref requestCount) >= 4,
                TimeSpan.FromSeconds(5));

            // There are two targets per cycle, so at least two completed cycles
            // prove that the configured interval is used instead of the old 5 s.
            Assert.True(Volatile.Read(ref requestCount) >= 4);
        }

        [Fact]
        public async Task FunctionScrapeIntervalOverridesSlowerGlobalCadence()
        {
            var deployments = BuildDeploymentsForScrape();
            var function = deployments.Functions.Single() with
            {
                Scale = new ScaleConfig
                {
                    ScrapeIntervalMilliseconds = 1_000,
                    Triggers = [new ScaleTrigger(Query: "metric_one", Threshold: 1)]
                }
            };
            deployments = deployments with { Functions = [function] };
            var requestCount = 0;
            var handler = new DelegateHttpHandler((_, _) =>
            {
                Interlocked.Increment(ref requestCount);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("metric_one 1", Encoding.UTF8, "text/plain")
                });
            });
            using var http = new HttpClient(handler);
            var store = CreateStore(out var registry, "metric_one");
            var worker = NewWorker(
                deployments,
                http,
                isMaster: true,
                store,
                registry,
                delayMs: 0,
                metricsScrapingOptions: new MetricsScrapingOptions
                {
                    ScrapeIntervalMilliseconds = 5_000
                });

            await RunUntilAndStopAsync(
                worker,
                () => Volatile.Read(ref requestCount) >= 4,
                TimeSpan.FromSeconds(3));

            Assert.True(Volatile.Read(ref requestCount) >= 4);
        }

        [Fact]
        public async Task TargetsAreScrapedWithBoundedParallelism()
        {
            var deployments = BuildDeploymentsForScrape();
            var currentConcurrency = 0;
            var maximumConcurrency = 0;
            var bothTargetsStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new DelegateHttpHandler(async (_, cancellationToken) =>
            {
                var current = Interlocked.Increment(ref currentConcurrency);
                var observed = Volatile.Read(ref maximumConcurrency);
                while (current > observed)
                {
                    var previous = Interlocked.CompareExchange(
                        ref maximumConcurrency,
                        current,
                        observed);
                    if (previous == observed)
                        break;
                    observed = previous;
                }

                if (current >= 2)
                    bothTargetsStarted.TrySetResult();

                await bothTargetsStarted.Task.WaitAsync(cancellationToken);
                Interlocked.Decrement(ref currentConcurrency);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("metric_one 1", Encoding.UTF8, "text/plain")
                };
            });
            using var http = new HttpClient(handler);
            var store = CreateStore(out var registry, "metric_one");
            var worker = NewWorker(
                deployments,
                http,
                isMaster: true,
                store,
                registry,
                metricsScrapingOptions: new MetricsScrapingOptions
                {
                    MaxConcurrentTargets = 2
                });

            await RunUntilAndStopAsync(
                worker,
                () => Volatile.Read(ref maximumConcurrency) >= 2,
                TimeSpan.FromSeconds(3));

            Assert.Equal(2, maximumConcurrency);
        }

        [Fact]
        public async Task Follower_DoesNotReloadPayloadWhenVersionIsUnchanged()
        {
            var deployments = BuildDeploymentsForScrape();
            var sourceStore = CreateStore(out _, "metric_one");
            sourceStore.Add(
                100,
                "dep-a",
                "10.1.0.1",
                new Dictionary<string, double> { ["metric_one"] = 7 });
            var db = new InMemoryDatabaseService();
            await db.SetAsync(
                "metrics:store",
                MemoryPack.MemoryPackSerializer.Serialize(sourceStore.CreateRecord()));
            await db.SetAsync("metrics:store:version", Guid.NewGuid().ToByteArray());

            using var http = new HttpClient(
                new MapHttpHandler(Array.Empty<(string, HttpStatusCode, string)>()));
            var hydratedStore = CreateStore(out var registry, "metric_one");
            var worker = NewWorker(
                deployments,
                http,
                isMaster: false,
                hydratedStore,
                registry,
                database: db);

            await RunUntilAndStopAsync(
                worker,
                () => db.GetCount("metrics:store:version") >= 2,
                TimeSpan.FromSeconds(5));

            Assert.NotEmpty(hydratedStore.Snapshot());
            Assert.True(db.GetCount("metrics:store:version") >= 2);
            Assert.Equal(1, db.GetCount("metrics:store"));
        }

        [Fact]
        public async Task Follower_ReloadsPayloadWhenVersionChanges()
        {
            var deployments = BuildDeploymentsForScrape();
            var sourceStore = CreateStore(out _, "metric_one");
            sourceStore.Add(
                100,
                "dep-a",
                "10.1.0.1",
                new Dictionary<string, double> { ["metric_one"] = 7 });
            var db = new InMemoryDatabaseService();
            await db.SetAsync(
                "metrics:store",
                MemoryPack.MemoryPackSerializer.Serialize(sourceStore.CreateRecord()));
            await db.SetAsync("metrics:store:version", Guid.NewGuid().ToByteArray());

            using var http = new HttpClient(
                new MapHttpHandler(Array.Empty<(string, HttpStatusCode, string)>()));
            var hydratedStore = CreateStore(out var registry, "metric_one");
            var worker = NewWorker(
                deployments,
                http,
                isMaster: false,
                hydratedStore,
                registry,
                database: db);

            await worker.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(
                    () => hydratedStore.LatestTimestamp == 100,
                    TimeSpan.FromSeconds(5));

                sourceStore.Add(
                    105,
                    "dep-a",
                    "10.1.0.1",
                    new Dictionary<string, double> { ["metric_one"] = 9 });
                await db.SetAsync(
                    "metrics:store",
                    MemoryPack.MemoryPackSerializer.Serialize(sourceStore.CreateRecord()));
                await db.SetAsync("metrics:store:version", Guid.NewGuid().ToByteArray());

                await WaitUntilAsync(
                    () => hydratedStore.LatestTimestamp == 105,
                    TimeSpan.FromSeconds(5));
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }

            Assert.Equal(
                9,
                hydratedStore.Snapshot()[105]["dep-a"]["10.1.0.1"]["metric_one"]);
            Assert.Equal(2, db.GetCount("metrics:store"));
        }

        [Fact]
        public async Task Follower_HydratesLegacyUnversionedRecordOnlyOnce()
        {
            var deployments = BuildDeploymentsForScrape();
            var sourceStore = CreateStore(out _, "metric_one");
            sourceStore.Add(
                100,
                "dep-a",
                "10.1.0.1",
                new Dictionary<string, double> { ["metric_one"] = 7 });
            var db = new InMemoryDatabaseService();
            await db.SetAsync(
                "metrics:store",
                MemoryPack.MemoryPackSerializer.Serialize(sourceStore.CreateRecord()));

            using var http = new HttpClient(
                new MapHttpHandler(Array.Empty<(string, HttpStatusCode, string)>()));
            var hydratedStore = CreateStore(out var registry, "metric_one");
            var worker = NewWorker(
                deployments,
                http,
                isMaster: false,
                hydratedStore,
                registry,
                database: db);

            await RunUntilAndStopAsync(
                worker,
                () => db.GetCount("metrics:store:version") >= 2,
                TimeSpan.FromSeconds(5));

            Assert.NotEmpty(hydratedStore.Snapshot());
            Assert.True(db.GetCount("metrics:store:version") >= 2);
            Assert.Equal(1, db.GetCount("metrics:store"));
        }
    }
}
