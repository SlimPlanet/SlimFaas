using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using SlimFaas.Database;
using SlimFaas.Endpoints;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using SlimFaas.Security;
using SlimFaas.WebSocket;
using KubernetesJob = SlimFaas.Kubernetes.Job;

namespace SlimFaas.Tests.Endpoints;

public class EventEndpointsTests
{
    private static IOptions<SlimFaasOptions> CreateSlimFaasOptions()
    {
        return Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions
        {
            Namespace = "default",
            BaseFunctionPodUrl = "http://{pod_ip}:{pod_port}",
            BaseSlimDataUrl = "http://{pod_name}.{service_name}.{namespace}.svc:3262"
        });
    }

    private static INamespaceProvider CreateNamespaceProvider()
    {
        var mock = new Mock<INamespaceProvider>();
        mock.SetupGet(n => n.CurrentNamespace).Returns("default");
        return mock.Object;
    }

    private static DeploymentsInformations CreateTestDeployments()
    {
        var function = new DeploymentInformation(
            Replicas: 1,
            Deployment: "test-function",
            SubscribeEvents: new List<SubscribeEvent>
            {
                new SubscribeEvent("test-event", FunctionVisibility.Public)
            },
            PathsStartWithVisibility: new List<PathVisibility>(),
            Namespace: "default",
            Configuration: new SlimFaasConfiguration
            {
                DefaultPublish = new SlimFaasDefaultConfiguration
                {
                    HttpTimeout = 30
                }
            },
            Pods: new List<PodInformation>
            {
                new PodInformation("test-pod-0", true, true, "10.0.0.1", "test-function", new List<int> { 8080 })
                {
                    EndpointUrl = "http://127.0.0.1:5051/debug-base"
                }
            },
            EndpointReady: true
        );

        return new DeploymentsInformations(
            new List<DeploymentInformation> { function },
            new SlimFaasDeploymentInformation(1, new List<PodInformation>
            {
                new("slimfaas-pod", true, true, "10.0.0.100", "slimfaas", new List<int> { 5000 })
            }),
            new List<PodInformation>()
        );
    }

    [Theory]
    [InlineData("GET", false)]
    [InlineData("POST", false)]
    [InlineData("PUT", false)]
    [InlineData("DELETE", false)]
    [InlineData("PATCH", false)]
    [InlineData("HEAD", false)]
    [InlineData("OPTIONS", false)]
    [InlineData("POST", true)]
    public async Task PublishEvent_SupportsHttpMethodsAndCancelsAbortedBodyReads(string httpMethod, bool abortBodyRead)
    {
        // Arrange
        var deployments = CreateTestDeployments();
        var replicasServiceMock = new Mock<IReplicasService>();
        replicasServiceMock.Setup(r => r.Deployments).Returns(deployments);

        var history = new HistoryHttpMemoryService();
        bool observedActive = false;
        var sendClientMock = new Mock<ISendClient>();
        sendClientMock
            .Setup(s => s.SendHttpRequestAsync(
                It.IsAny<CustomRequest>(),
                It.IsAny<SlimFaasDefaultConfiguration>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationTokenSource?>(),
                It.IsAny<Proxy?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), activityCorrelationId: It.IsAny<string?>()))
            .Callback(() => observedActive = history.HasActiveCalls("test-function"))
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        var jobServiceMock = new Mock<IJobService>();
        jobServiceMock.Setup(j => j.Jobs).Returns(new List<KubernetesJob>());

        var accessPolicyMock = new Mock<IFunctionAccessPolicy>();
        accessPolicyMock
            .Setup(a => a.GetAllowedSubscribers(It.IsAny<HttpContext>(), "test-event"))
            .Returns(new List<DeploymentInformation> { deployments.Functions[0] });

        using var requestAborted = new CancellationTokenSource();
        if (abortBodyRead)
            await requestAborted.CancelAsync();

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder
                    .UseTestServer()
                    .ConfigureServices(s =>
                    {
                        s.AddSingleton(history);
                        s.AddSingleton(sendClientMock.Object);
                        s.AddSingleton(replicasServiceMock.Object);
                        s.AddSingleton(jobServiceMock.Object);
                        s.AddSingleton(accessPolicyMock.Object);
                        s.AddSingleton<ISlimFaasPorts, SlimFaasPortsMock>();
                        s.AddSingleton<IWebSocketSendClient, WebSocketSendClientMock>();
                        s.AddSingleton(CreateSlimFaasOptions());
                        s.AddSingleton(CreateNamespaceProvider());
                        s.AddSingleton<NetworkActivityTracker>();
                        s.AddRouting();
                    })
                    .Configure(app =>
                    {
                        if (abortBodyRead)
                        {
                            app.Use((context, next) =>
                            {
                                context.RequestAborted = requestAborted.Token;
                                return next(context);
                            });
                        }
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapEventEndpoints());
                    });
            })
            .StartAsync();

        // Act
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(new HttpMethod(httpMethod), "http://localhost:5000/publish-event/test-event");
        if (abortBodyRead)
        {
            request.Content = new StringContent("event payload");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(request));
            Assert.Empty(sendClientMock.Invocations);
            return;
        }
        var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(observedActive);
        Assert.False(history.HasActiveCalls("test-function"));
        Assert.Contains("test-function", history.PendingCalls());
        sendClientMock.Verify(s => s.SendHttpRequestAsync(
            It.IsAny<CustomRequest>(),
            It.IsAny<SlimFaasDefaultConfiguration>(),
            "http://127.0.0.1:5051/debug-base",
            It.IsAny<CancellationTokenSource?>(),
            It.IsAny<Proxy?>(),
            It.IsAny<string?>(),
            NetworkActivityTracker.Actors.SlimFaas,
            It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), activityCorrelationId: It.IsAny<string?>()), Times.Once);
    }

    [Theory]
    [InlineData("GET", "/path")]
    [InlineData("POST", "/path")]
    [InlineData("PUT", "/api/resource")]
    [InlineData("DELETE", "/api/resource/123")]
    [InlineData("PATCH", "/update")]
    public async Task PublishEvent_WithFunctionPath_AllHttpMethods_ShouldBeAccepted(string httpMethod, string functionPath)
    {
        // Arrange
        var deployments = CreateTestDeployments();
        var replicasServiceMock = new Mock<IReplicasService>();
        replicasServiceMock.Setup(r => r.Deployments).Returns(deployments);

        var sendClientMock = new Mock<ISendClient>();
        sendClientMock
            .Setup(s => s.SendHttpRequestAsync(
                It.IsAny<CustomRequest>(),
                It.IsAny<SlimFaasDefaultConfiguration>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationTokenSource?>(),
                It.IsAny<Proxy?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), activityCorrelationId: It.IsAny<string?>()))
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        var jobServiceMock = new Mock<IJobService>();
        jobServiceMock.Setup(j => j.Jobs).Returns(new List<KubernetesJob>());

        var accessPolicyMock = new Mock<IFunctionAccessPolicy>();
        accessPolicyMock
            .Setup(a => a.GetAllowedSubscribers(It.IsAny<HttpContext>(), "test-event"))
            .Returns(new List<DeploymentInformation> { deployments.Functions[0] });

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder
                    .UseTestServer()
                    .ConfigureServices(s =>
                    {
                        s.AddSingleton<HistoryHttpMemoryService>();
                        s.AddSingleton(sendClientMock.Object);
                        s.AddSingleton(replicasServiceMock.Object);
                        s.AddSingleton(jobServiceMock.Object);
                        s.AddSingleton(accessPolicyMock.Object);
                        s.AddSingleton<ISlimFaasPorts, SlimFaasPortsMock>();
                        s.AddSingleton<IWebSocketSendClient, WebSocketSendClientMock>();
                        s.AddSingleton(CreateSlimFaasOptions());
                        s.AddSingleton(CreateNamespaceProvider());
                        s.AddSingleton<NetworkActivityTracker>();
                        s.AddRouting();
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapEventEndpoints());
                    });
            })
            .StartAsync();

        // Act
        var client = host.GetTestClient();
        var request = new HttpRequestMessage(new HttpMethod(httpMethod), $"http://localhost:5000/publish-event/test-event{functionPath}");
        var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task PublishEvent_NoSubscribers_ShouldReturnNotFound()
    {
        // Arrange
        var deployments = CreateTestDeployments();
        var replicasServiceMock = new Mock<IReplicasService>();
        replicasServiceMock.Setup(r => r.Deployments).Returns(deployments);

        var sendClientMock = new Mock<ISendClient>();
        var jobServiceMock = new Mock<IJobService>();
        jobServiceMock.Setup(j => j.Jobs).Returns(new List<KubernetesJob>());
        var activityTracker = new NetworkActivityTracker();

        var accessPolicyMock = new Mock<IFunctionAccessPolicy>();
        accessPolicyMock
            .Setup(a => a.GetAllowedSubscribers(It.IsAny<HttpContext>(), "non-existing-event"))
            .Returns(new List<DeploymentInformation>());

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder
                    .UseTestServer()
                    .ConfigureServices(s =>
                    {
                        s.AddSingleton<HistoryHttpMemoryService>();
                        s.AddSingleton(sendClientMock.Object);
                        s.AddSingleton(replicasServiceMock.Object);
                        s.AddSingleton(jobServiceMock.Object);
                        s.AddSingleton(accessPolicyMock.Object);
                        s.AddSingleton<ISlimFaasPorts, SlimFaasPortsMock>();
                        s.AddSingleton<IWebSocketSendClient, WebSocketSendClientMock>();
                        s.AddSingleton(CreateSlimFaasOptions());
                        s.AddSingleton(CreateNamespaceProvider());
                        s.AddSingleton(activityTracker);
                        s.AddRouting();
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapEventEndpoints());
                    });
            })
            .StartAsync();

        // Act
        var client = host.GetTestClient();
        var response = await client.PostAsync("http://localhost:5000/publish-event/non-existing-event", new StringContent(""));

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var events = activityTracker.GetRecent();
        var requestIn = Assert.Single(events, e => e.Type == NetworkActivityTracker.EventTypes.RequestIn);
        var requestEnd = Assert.Single(events, e => e.Type == NetworkActivityTracker.EventTypes.RequestEnd);
        Assert.Equal(requestIn.Id, requestEnd.CorrelationId);
    }

    [Fact]
    public async Task PublishEvent_MultiplePods_ShouldSendToAllReadyPods()
    {
        // Arrange
        var function = new DeploymentInformation(
            Replicas: 3,
            Deployment: "test-function",
            SubscribeEvents: new List<SubscribeEvent>
            {
                new SubscribeEvent("test-event", FunctionVisibility.Public)
            },
            PathsStartWithVisibility: new List<PathVisibility>(),
            Namespace: "default",
            Configuration: new SlimFaasConfiguration
            {
                DefaultPublish = new SlimFaasDefaultConfiguration { HttpTimeout = 30 }
            },
            Pods: new List<PodInformation>
            {
                new PodInformation("test-pod-0", true, true, "10.0.0.1", "test-function", new List<int> { 8080 }),
                new PodInformation("test-pod-1", true, true, "10.0.0.2", "test-function", new List<int> { 8080 }),
                new PodInformation("test-pod-2", false, false, "10.0.0.3", "test-function", new List<int> { 8080 }) // Not ready
            },
            EndpointReady: true
        );

        var deployments = new DeploymentsInformations(
            new List<DeploymentInformation> { function },
            new SlimFaasDeploymentInformation(1, new List<PodInformation>
            {
                new("slimfaas-pod", true, true, "10.0.0.100", "slimfaas", new List<int> { 5000 })
            }),
            new List<PodInformation>()
        );

        var replicasServiceMock = new Mock<IReplicasService>();
        replicasServiceMock.Setup(r => r.Deployments).Returns(deployments);

        var sendClientMock = new Mock<ISendClient>();
        sendClientMock
            .Setup(s => s.SendHttpRequestAsync(
                It.IsAny<CustomRequest>(),
                It.IsAny<SlimFaasDefaultConfiguration>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationTokenSource?>(),
                It.IsAny<Proxy?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), activityCorrelationId: It.IsAny<string?>()))
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        var jobServiceMock = new Mock<IJobService>();
        jobServiceMock.Setup(j => j.Jobs).Returns(new List<KubernetesJob>());

        var accessPolicyMock = new Mock<IFunctionAccessPolicy>();
        accessPolicyMock
            .Setup(a => a.GetAllowedSubscribers(It.IsAny<HttpContext>(), "test-event"))
            .Returns(new List<DeploymentInformation> { function });

        using IHost host = await new HostBuilder()
            .ConfigureWebHost(webBuilder =>
            {
                webBuilder
                    .UseTestServer()
                    .ConfigureServices(s =>
                    {
                        s.AddSingleton<HistoryHttpMemoryService>();
                        s.AddSingleton(sendClientMock.Object);
                        s.AddSingleton(replicasServiceMock.Object);
                        s.AddSingleton(jobServiceMock.Object);
                        s.AddSingleton(accessPolicyMock.Object);
                        s.AddSingleton<ISlimFaasPorts, SlimFaasPortsMock>();
                        s.AddSingleton<IWebSocketSendClient, WebSocketSendClientMock>();
                        s.AddSingleton(CreateSlimFaasOptions());
                        s.AddSingleton(CreateNamespaceProvider());
                        s.AddSingleton<NetworkActivityTracker>();
                        s.AddRouting();
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapEventEndpoints());
                    });
            })
            .StartAsync();

        // Act
        var client = host.GetTestClient();
        var response = await client.PostAsync("http://localhost:5000/publish-event/test-event", new StringContent(""));

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        // Should be called 2 times (only for ready pods)
        sendClientMock.Verify(s => s.SendHttpRequestAsync(
            It.IsAny<CustomRequest>(),
            It.IsAny<SlimFaasDefaultConfiguration>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationTokenSource?>(),
            It.IsAny<Proxy?>(),
            It.Is<string?>(targetPod => targetPod == "test-pod-0"),
            NetworkActivityTracker.Actors.SlimFaas,
            It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), activityCorrelationId: It.IsAny<string?>()), Times.Once);
        sendClientMock.Verify(s => s.SendHttpRequestAsync(
            It.IsAny<CustomRequest>(),
            It.IsAny<SlimFaasDefaultConfiguration>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationTokenSource?>(),
            It.IsAny<Proxy?>(),
            It.Is<string?>(targetPod => targetPod == "test-pod-1"),
            NetworkActivityTracker.Actors.SlimFaas,
            It.IsAny<string?>(), It.IsAny<Stream?>(), It.IsAny<string?>(), activityCorrelationId: It.IsAny<string?>()), Times.Once);

        NetworkActivityTracker activityTracker = host.Services.GetRequiredService<NetworkActivityTracker>();
        NetworkActivityEvent[] publishEvents = activityTracker.GetRecent()
            .Where(item =>
                item.Type == NetworkActivityTracker.EventTypes.EventPublish &&
                item.Source == NetworkActivityTracker.Actors.SlimFaas &&
                item.Target == "test-function")
            .ToArray();
        var ingress = Assert.Single(activityTracker.GetRecent(), e => e.Type == "request_in");
        var publication = Assert.Single(activityTracker.GetRecent(), e => e.Type == "event_publish" && e.Target == "slimfaas");
        Assert.Equal(ingress.Id, publication.CorrelationId);
        Assert.All(publishEvents, e => Assert.Equal(publication.Id, e.CorrelationId));
        Assert.All(sendClientMock.Invocations, invocation =>
            Assert.Contains(publishEvents, e => e.Id == (string?)invocation.Arguments[10]));
        Assert.Equal(2, publishEvents.Length);
        Assert.Equal(
            new string?[] { "test-pod-0", "test-pod-1" },
            publishEvents.Select(item => item.TargetPod).Order().ToArray());
    }
}
