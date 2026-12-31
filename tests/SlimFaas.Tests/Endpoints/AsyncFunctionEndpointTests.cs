using System.Net;
using System.Text;
using MemoryPack;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using SlimData;
using SlimData.ClusterFiles;
using SlimData.Commands;
using SlimFaas.Database;
using SlimFaas.Endpoints;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;
using SlimFaas.Local;
using SlimFaas.Options;
using SlimFaas.Security;
using SlimFaas.WebSocket;
using KubernetesJob = SlimFaas.Kubernetes.Job;

namespace SlimFaas.Tests.Endpoints;

public class AsyncFunctionEndpointTests
{
    private sealed class UnknownLengthContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static KeyValueCommandResult Applied(byte[]? value = null)
    {
        var result = new KeyValueCommandResult();
        result.SetApplied(value ?? Array.Empty<byte>());
        return result;
    }

    [Theory]
    [InlineData("/async-function/fibonacci/download", HttpStatusCode.Accepted)]
    [InlineData("/async-function/wrong/download", HttpStatusCode.NotFound)]
    [InlineData("/async-function/fibonacci/compute", HttpStatusCode.Accepted, 9002)]
    [InlineData("/async-function/fibonacci/private", HttpStatusCode.Forbidden, 9002)]
    [InlineData("/async-function/fibonacci/private", HttpStatusCode.Accepted, 5000)]
    [InlineData("/async-function/fibonacci/private", HttpStatusCode.NotFound, 5003)]
    public async Task CallFunctionInAsyncSyncModeAndReturnOk(string path, HttpStatusCode expected, int? listenerPort = null)
    {
        Mock<IWakeUpFunction> wakeUpFunctionMock = new();
        Mock<IJobService> jobServiceMock = new();

        if (listenerPort == 9002)
            jobServiceMock.SetupGet(service => service.Jobs).Returns(
                [new KubernetesJob("trusted-job", JobStatus.Running, ["10.42.0.17"], [], "id", 0, 0)]);

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder
                    .UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddSingleton<HistoryHttpMemoryService, HistoryHttpMemoryService>();
                        services.AddSingleton<ISendClient, SendClientMock>();
                        services.AddSingleton<ISlimFaasQueue, MemorySlimFaasQueue>();
                        services.AddSingleton<ISlimFaasPorts, SlimFaasPortsMock>();
                        services.AddSingleton<IReplicasService, MemoryReplicas2ReplicasService>();
                        services.AddSingleton<IWakeUpFunction>(_ => wakeUpFunctionMock.Object);
                        services.AddSingleton<IJobService>(_ => jobServiceMock.Object);
                        services.AddSingleton<IFunctionAccessPolicy, DefaultFunctionAccessPolicy>();
                        services.AddSingleton<IWebSocketFunctionRepository, WebSocketFunctionRepositoryMock>();
                        services.AddSingleton<IClusterFileSync>(_ => new Mock<IClusterFileSync>().Object);
                        services.AddSingleton<IDatabaseService>(_ => new Mock<IDatabaseService>().Object);
                        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions
                        {
                            Namespace = "default",
                            BaseFunctionUrl = "http://{pod_ip}:{pod_port}"
                        }));
                        var namespaceProviderMock = new Mock<INamespaceProvider>();
                        namespaceProviderMock.SetupGet(n => n.CurrentNamespace).Returns("default");
                        services.AddSingleton<INamespaceProvider>(namespaceProviderMock.Object);
                        services.AddMemoryCache();
                        services.AddSingleton<FunctionStatusCache>();
                        services.AddSingleton<WakeUpGate>();
                        services.AddSingleton<NetworkActivityTracker>();
                        services.AddRouting();
                    })
                    .Configure(app =>
                    {
                        if (listenerPort.HasValue)
                        {
                            app.Use(async (context, next) =>
                            {
                                context.Connection.LocalPort = listenerPort.Value;
                                context.Connection.RemoteIpAddress = IPAddress.Parse("10.42.0.17");
                                await next(context);
                            });
                            app.Use(new FunctionListeners(9002, 5000).RouteAsync);
                        }
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapSlimFaasEndpoints());
                    });
            })
            .StartAsync();

        HttpResponseMessage response = await host.GetTestClient().GetAsync($"http://localhost:5000{path}");

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallFunctionInAsyncMode_FromJob_RecordsCorrelatedJobActivity(bool localGateway)
    {
        const string jobRunName = "daily-report-slimfaas-job-b2";
        var tracker = new NetworkActivityTracker();
        var jobServiceMock = new Mock<IJobService>();
        jobServiceMock.SetupGet(service => service.Jobs).Returns(
        [
            new KubernetesJob(
                jobRunName,
                JobStatus.Running,
                ["10.42.0.17"],
                [],
                "element-2",
                0,
                0)
        ]);

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder
                    .UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddSingleton<HistoryHttpMemoryService>();
                        services.AddSingleton<ISendClient, SendClientMock>();
                        services.AddSingleton<ISlimFaasQueue, MemorySlimFaasQueue>();
                        services.AddSingleton<ISlimFaasPorts, SlimFaasPortsMock>();
                        services.AddSingleton<IReplicasService, MemoryReplicasService>();
                        services.AddSingleton<IWakeUpFunction>(_ => new Mock<IWakeUpFunction>().Object);
                        services.AddSingleton<IJobService>(_ => jobServiceMock.Object);
                        services.AddSingleton<IFunctionAccessPolicy, DefaultFunctionAccessPolicy>();
                        services.AddSingleton<IWebSocketFunctionRepository, WebSocketFunctionRepositoryMock>();
                        services.AddSingleton<IClusterFileSync>(_ => new Mock<IClusterFileSync>().Object);
                        services.AddSingleton<IDatabaseService>(_ => new Mock<IDatabaseService>().Object);
                        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions
                        {
                            Namespace = "default",
                            BaseFunctionUrl = "http://{pod_ip}:{pod_port}",
                            Process = new ProcessOrchestratorOptions
                            {
                                Token = "test-token"
                            }
                        }));
                        var namespaceProviderMock = new Mock<INamespaceProvider>();
                        namespaceProviderMock.SetupGet(n => n.CurrentNamespace).Returns("default");
                        services.AddSingleton<INamespaceProvider>(namespaceProviderMock.Object);
                        services.AddMemoryCache();
                        services.AddSingleton<FunctionStatusCache>();
                        services.AddSingleton<WakeUpGate>();
                        services.AddSingleton(tracker);
                        services.AddRouting();
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapSlimFaasEndpoints());
                    });
            })
            .StartAsync();

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "http://localhost:5000/async-function/fibonacci/compute");
        if (localGateway)
        {
            request.Headers.TryAddWithoutValidation(LocalWorkloadGateway.JobHeaderName, jobRunName);
            request.Headers.TryAddWithoutValidation(LocalWorkloadGateway.SignatureHeaderName,
                LocalWorkloadGateway.CreateSignature(jobRunName, "test-token"));
        }
        else request.Headers.TryAddWithoutValidation("X-Forwarded-For", "10.42.0.17");

        HttpResponseMessage response = await host.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var events = tracker.GetRecent();
        Assert.Equal(2, events.Count);
        Assert.Equal(NetworkActivityTracker.EventTypes.RequestIn, events[0].Type);
        Assert.Equal("daily-report", events[0].Source);
        Assert.Equal(jobRunName, events[0].SourcePod);
        Assert.Equal(NetworkActivityTracker.EventTypes.Enqueue, events[1].Type);
        Assert.Equal(events[0].Id, events[1].CorrelationId);
        Assert.Equal(jobRunName, events[1].SourcePod);
    }

    /// <summary>
    /// Vérifie que lorsque le body d'une requête async dépasse 1 Mo :
    /// - le payload est offloadé via BroadcastFilePutAsync (broadcast cluster)
    /// - les métadonnées sont persistées en base via db.SetAsync
    /// - la CustomRequest mise en queue contient un OffloadedFileId non nul et un Body null
    /// </summary>
    public static IEnumerable<object[]> OffloadBoundaryCases()
    {
        foreach (int threshold in new[] { 128 * 1024, 256 * 1024, 512 * 1024, 1024 * 1024 })
        foreach (int delta in new[] { -1, 0, 1 })
        foreach (bool unknownLength in new[] { false, true })
        foreach (bool rootPath in new[] { false, true })
        foreach (bool durableAdmission in new[] { false, true })
            yield return new object[] { threshold, delta, unknownLength, rootPath, durableAdmission };

        foreach (bool unknownLength in new[] { false, true })
        foreach (bool durableAdmission in new[] { false, true })
            yield return new object[] { 1024 * 1024, 1024 * 1024, unknownLength, false, durableAdmission };
    }

    [Theory]
    [InlineData(65536, 1, false, false, false, 1)]
    [InlineData(65536, 1, true, true, false, 1)]
    [InlineData(65536, 1, true, false, true, 1)]
    [InlineData(65536, 1, false, true, true, 1)]
    [InlineData(65536, 0, true, false, false, 1)]
    [InlineData(65536, 1, false, false, true, 1048576)]
    [InlineData(65536, 1, false, false, false, 1048576)]
    [MemberData(nameof(OffloadBoundaryCases))]
    public async Task Async_body_offload_uses_the_configured_strict_boundary(
        int threshold, int delta, bool unknownLength, bool rootPath, bool durableAdmission, long budget = 0)
    {
        // ---------- mocks pour la capture ----------
        Mock<IClusterFileSync> fileSyncMock = new(MockBehavior.Strict);
        Mock<IDatabaseService> dbMock = new(MockBehavior.Strict);
        Mock<ISlimFaasQueue> queueMock = new();
        var durableOrder = new List<string>();

        // BroadcastFilePutAsync doit être appelé exactement une fois
        string? capturedFileId = null;
        byte[]? capturedOffloadedBody = null;
        fileSyncMock
            .Setup(s => s.BroadcastFilePutAsync(
                It.IsAny<string>(),
                It.IsAny<Stream>(),
                It.IsAny<string>(),
                It.IsAny<long>(),
                false,
                It.IsAny<long?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IDictionary<string, string>?>()))
            .Returns(async (
                string id,
                Stream content,
                string _,
                long _,
                bool _,
                long? _,
                CancellationToken ct,
                IDictionary<string, string>? _) =>
            {
                capturedFileId = id;
                using MemoryStream copy = new();
                await content.CopyToAsync(copy, ct);
                capturedOffloadedBody = copy.ToArray();
                return new FilePutResult("abc123sha", "application/octet-stream", capturedOffloadedBody.Length);
            });

        // La métadonnée durable utilise la même priorité faible latence que la queue.
        string? capturedMetaKey = null;
        byte[]? capturedMetaBytes = null;
        dbMock
            .Setup(d => d.SetQueueMetadataAsync(It.IsAny<string>(), It.IsAny<byte[]>()))
            .Callback<string, byte[]>((k, v) =>
            {
                capturedMetaKey = k;
                capturedMetaBytes = v;
                durableOrder.Add("metadata");
            })
            .ReturnsAsync(() => Applied(capturedMetaBytes));

        // La queue capture le message enqueué pour pouvoir l'inspecter
        byte[]? enqueuedPayload = null;
        queueMock
            .Setup(q => q.EnqueueAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<RetryInformation>(), It.IsAny<string?>()))
            .Callback<string, byte[], RetryInformation, string?>((_, data, _, _) =>
            {
                enqueuedPayload = data;
                durableOrder.Add("enqueue");
            })
            .ReturnsAsync(Guid.NewGuid().ToString());

        var admissionMock = new Mock<IFileAdmissionService>(MockBehavior.Strict);
        admissionMock.SetupGet(value => value.Enabled).Returns(durableAdmission);
        admissionMock.Setup(value => value.PrepareAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<long>(), It.IsAny<IDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string id, Stream body, string contentType, string fileName, long reservation,
                IDictionary<string, string>? tags, CancellationToken token) =>
            {
                FilePutResult put = await fileSyncMock.Object.BroadcastFilePutAsync(id, body, contentType, reservation, false, null, token, tags);
                var metadata = new DataSetMetadata(put.Sha256Hex, put.Length, put.ContentType, fileName, tags);
                capturedMetaKey = DataFileKeys.MetaKey(id);
                capturedMetaBytes = MemoryPackSerializer.Serialize(metadata);
                durableOrder.Add("prepared");
                return new PreparedFileAdmission(id, Guid.NewGuid().ToString("N"), DateTime.UtcNow.AddMinutes(2).Ticks, metadata, []);
            });
        admissionMock.Setup(value => value.CommitQueueAsync(It.IsAny<PreparedFileAdmission>(), "fibonacci", It.IsAny<string>(),
                It.IsAny<byte[]>(), It.IsAny<RetryInformation>(), It.IsAny<CancellationToken>()))
            .Callback<PreparedFileAdmission, string, string, byte[], RetryInformation, CancellationToken>((_, _, _, packet, _, _) =>
            {
                enqueuedPayload = packet;
                durableOrder.Add("atomic");
            }).Returns(Task.CompletedTask);

        var fibonacciConfig = new SlimFaasConfiguration
        {
            DefaultAsync = new SlimFaasDefaultConfiguration()
        };

        Mock<IReplicasService> replicasServiceMock = new();
        replicasServiceMock.Setup(r => r.Deployments).Returns(new DeploymentsInformations(
            Functions: new List<DeploymentInformation>
            {
                new(Replicas: 1, Deployment: "fibonacci", Namespace: "default",
                    Configuration: fibonacciConfig,
                    Pods: new List<PodInformation> { new("pod1", true, true, "1", "fibonacci", new List<int> { 8080 }) },
                    EndpointReady: true)
            },
            SlimFaas: new SlimFaasDeploymentInformation(1, new List<PodInformation>()),
            Pods: new List<PodInformation>()));

        // Body de plus de 1 Mo
        byte[] largeBody = new byte[threshold + delta];
        new Random(42).NextBytes(largeBody);
        var limits = new AsyncAdmissionOptions { MaxFileBytes = budget };
        var gate = new AsyncAdmissionGate(limits, _ => (0, 0), TimeProvider.System);
        gate.Observe(true, true);
        gate.StorageSample(long.MaxValue);

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder
                    .UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddSingleton<HistoryHttpMemoryService, HistoryHttpMemoryService>();
                        services.AddSingleton<ISendClient, SendClientMock>();
                        services.AddSingleton<ISlimFaasQueue>(_ => queueMock.Object);
                        services.AddSingleton<ISlimFaasPorts, SlimFaasPortsMock>();
                        services.AddSingleton<IReplicasService>(_ => replicasServiceMock.Object);
                        services.AddSingleton<IWakeUpFunction>(_ => new Mock<IWakeUpFunction>().Object);
                        services.AddSingleton<IJobService>(_ => new Mock<IJobService>().Object);
                        services.AddSingleton<IFunctionAccessPolicy, DefaultFunctionAccessPolicy>();
                        services.AddSingleton<IWebSocketFunctionRepository, WebSocketFunctionRepositoryMock>();
                        services.AddSingleton<IClusterFileSync>(_ => fileSyncMock.Object);
                        services.AddSingleton<IDatabaseService>(_ => dbMock.Object);
                        services.AddSingleton<IFileAdmissionService>(admissionMock.Object);
                        services.AddSingleton(gate);
                        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions
                        {
                            Namespace = "default",
                            AsyncBodyOffloadThresholdBytes = threshold,
                            AsyncAdmission = limits,
                            BaseFunctionUrl = "http://{pod_ip}:{pod_port}"
                        }));
                        var namespaceProviderMock = new Mock<INamespaceProvider>();
                        namespaceProviderMock.SetupGet(n => n.CurrentNamespace).Returns("default");
                        services.AddSingleton<INamespaceProvider>(namespaceProviderMock.Object);
                        services.AddMemoryCache();
                        services.AddSingleton<FunctionStatusCache>();
                        services.AddSingleton<WakeUpGate>();
                        services.AddSingleton<NetworkActivityTracker>();
                        services.AddRouting();
                    })
                    .Configure(app =>
                    {
                        app.Use(SlimFaas.Middleware.SlimDataCapacityErrorHandler.InvokeAsync);
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapSlimFaasEndpoints());
                    });
            })
            .StartAsync();

        // Envoi d'un POST avec un body > 1 Mo
        using HttpContent content = unknownLength ? new UnknownLengthContent(largeBody) : new ByteArrayContent(largeBody);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        if (unknownLength)
            Assert.Null(content.Headers.ContentLength);
        else
            Assert.Equal(largeBody.Length, content.Headers.ContentLength);
        HttpResponseMessage response = await host.GetTestClient()
            .PostAsync(rootPath ? "http://localhost:5000/async-function/fibonacci" : "http://localhost:5000/async-function/fibonacci/process", content);

        Assert.Equal(0, gate.FileUsage.Reserved);
        if (budget == 1 && delta > 0)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
            Assert.False(response.Headers.Contains(SlimQueuesWorker.SlimfaasElementId));
            Assert.Empty(durableOrder);
            Assert.Empty(fileSyncMock.Invocations);
            Assert.Empty(admissionMock.Invocations);
            Assert.Empty(dbMock.Invocations);
            Assert.Empty(queueMock.Invocations);
            return;
        }

        // L'endpoint doit retourner 202 Accepted
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        bool expectedOffload = largeBody.Length > threshold;
        Assert.Equal(expectedOffload
            ? (durableAdmission ? new[] { "prepared", "atomic" } : new[] { "metadata", "enqueue" })
            : new[] { "enqueue" }, durableOrder);
        if (expectedOffload && durableAdmission)
        {
            queueMock.Verify(value => value.EnqueueAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<RetryInformation>(), It.IsAny<string?>()), Times.Never);
            dbMock.Verify(value => value.SetQueueMetadataAsync(It.IsAny<string>(), It.IsAny<byte[]>()), Times.Never);
        }

        Assert.NotNull(enqueuedPayload);
        var enqueuedRequest = MemoryPackSerializer.Deserialize<CustomRequest>(enqueuedPayload!);
        if (!expectedOffload)
        {
            Assert.Null(enqueuedRequest.OffloadedFileId);
            Assert.Equal(largeBody, enqueuedRequest.Body);
            Assert.Null(capturedFileId);
            Assert.Null(capturedMetaKey);
            fileSyncMock.VerifyNoOtherCalls();
            dbMock.VerifyNoOtherCalls();
            return;
        }

        // BroadcastFilePutAsync doit avoir été appelé
        fileSyncMock.Verify(s => s.BroadcastFilePutAsync(
            It.IsAny<string>(),
            It.IsAny<Stream>(),
            It.IsAny<string>(),
            It.IsAny<long>(),
            false,
            It.IsAny<long?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IDictionary<string, string>?>()), Times.Once);

        // db.SetAsync doit avoir été appelé avec la clé de métadonnées
        Assert.NotNull(capturedMetaKey);
        Assert.NotNull(capturedFileId);
        Assert.Equal(DataFileKeys.MetaKey(capturedFileId), capturedMetaKey);

        // Les métadonnées doivent être désérialisables et cohérentes
        Assert.NotNull(capturedMetaBytes);
        var meta = MemoryPackSerializer.Deserialize<DataSetMetadata>(capturedMetaBytes!);
        Assert.Equal("abc123sha", meta!.Sha256Hex);

        // La CustomRequest enqueued doit avoir un OffloadedFileId non nul et Body null
        Assert.NotNull(enqueuedPayload);
        Assert.NotNull(enqueuedRequest.OffloadedFileId);
        Assert.Equal(capturedFileId, enqueuedRequest.OffloadedFileId);
        Assert.Null(enqueuedRequest.Body);
        Assert.Equal(largeBody, capturedOffloadedBody);
    }

    /// <summary>
    /// Vérifie que lorsque le body est inférieur au seuil (inférieur à 1 Mo),
    /// le payload est directement sérialisé dans la CustomRequest (Body non null, OffloadedFileId null).
    /// </summary>
    [Fact]
    public async Task WhenBodyBelowThreshold_ShouldSerializeBodyDirectlyAndNotOffload()
    {
        Mock<IClusterFileSync> fileSyncMock = new(MockBehavior.Strict);
        // Strict : BroadcastFilePutAsync ne doit jamais être appelé

        Mock<IDatabaseService> dbMock = new(MockBehavior.Strict);
        // SetAsync ne doit jamais être appelé pour une métadonnée de fichier

        Mock<ISlimFaasQueue> queueMock = new();
        byte[]? enqueuedPayload = null;
        queueMock
            .Setup(q => q.EnqueueAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<RetryInformation>(), It.IsAny<string?>()))
            .Callback<string, byte[], RetryInformation, string?>((_, data, _, _) => enqueuedPayload = data)
            .ReturnsAsync(Guid.NewGuid().ToString());

        var fibonacciConfig = new SlimFaasConfiguration
        {
            DefaultAsync = new SlimFaasDefaultConfiguration()
        };

        Mock<IReplicasService> replicasServiceMock = new();
        replicasServiceMock.Setup(r => r.Deployments).Returns(new DeploymentsInformations(
            Functions: new List<DeploymentInformation>
            {
                new(Replicas: 1, Deployment: "fibonacci", Namespace: "default",
                    Configuration: fibonacciConfig,
                    Pods: new List<PodInformation> { new("pod1", true, true, "1", "fibonacci", new List<int> { 8080 }) },
                    EndpointReady: true)
            },
            SlimFaas: new SlimFaasDeploymentInformation(1, new List<PodInformation>()),
            Pods: new List<PodInformation>()));

        // Body de 512 Ko (inférieur au seuil de 1 Mo)
        byte[] smallBody = Encoding.UTF8.GetBytes("hello small body");

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder
                    .UseTestServer()
                    .ConfigureServices(services =>
                    {
                        services.AddSingleton<HistoryHttpMemoryService, HistoryHttpMemoryService>();
                        services.AddSingleton<ISendClient, SendClientMock>();
                        services.AddSingleton<ISlimFaasQueue>(_ => queueMock.Object);
                        services.AddSingleton<ISlimFaasPorts, SlimFaasPortsMock>();
                        services.AddSingleton<IReplicasService>(_ => replicasServiceMock.Object);
                        services.AddSingleton<IWakeUpFunction>(_ => new Mock<IWakeUpFunction>().Object);
                        services.AddSingleton<IJobService>(_ => new Mock<IJobService>().Object);
                        services.AddSingleton<IFunctionAccessPolicy, DefaultFunctionAccessPolicy>();
                        services.AddSingleton<IWebSocketFunctionRepository, WebSocketFunctionRepositoryMock>();
                        services.AddSingleton<IClusterFileSync>(_ => fileSyncMock.Object);
                        services.AddSingleton<IDatabaseService>(_ => dbMock.Object);
                        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions
                        {
                            Namespace = "default",
                            BaseFunctionUrl = "http://{pod_ip}:{pod_port}"
                        }));
                        var namespaceProviderMock = new Mock<INamespaceProvider>();
                        namespaceProviderMock.SetupGet(n => n.CurrentNamespace).Returns("default");
                        services.AddSingleton<INamespaceProvider>(namespaceProviderMock.Object);
                        services.AddMemoryCache();
                        services.AddSingleton<FunctionStatusCache>();
                        services.AddSingleton<WakeUpGate>();
                        services.AddSingleton<NetworkActivityTracker>();
                        services.AddRouting();
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapSlimFaasEndpoints());
                    });
            })
            .StartAsync();

        using var content = new UnknownLengthContent(smallBody);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        Assert.Null(content.Headers.ContentLength);
        HttpResponseMessage response = await host.GetTestClient()
            .PostAsync("http://localhost:5000/async-function/fibonacci/process", content);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        // BroadcastFilePutAsync ne doit jamais avoir été appelé
        fileSyncMock.Verify(s => s.BroadcastFilePutAsync(
            It.IsAny<string>(),
            It.IsAny<Stream>(),
            It.IsAny<string>(),
            It.IsAny<long>(),
            It.IsAny<bool>(),
            It.IsAny<long?>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<IDictionary<string, string>?>()), Times.Never);

        // La CustomRequest enqueued doit avoir Body non null et OffloadedFileId null
        Assert.NotNull(enqueuedPayload);
        var enqueuedRequest = MemoryPackSerializer.Deserialize<CustomRequest>(enqueuedPayload!);
        Assert.Null(enqueuedRequest.OffloadedFileId);
        Assert.NotNull(enqueuedRequest.Body);
        Assert.Equal(smallBody, enqueuedRequest.Body);
    }
}
