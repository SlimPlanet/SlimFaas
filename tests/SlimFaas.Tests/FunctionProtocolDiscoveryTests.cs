using System.Net;
using System.Net.Sockets;
using SlimData;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using SlimFaas.Workers;

namespace SlimFaas.Tests;

public sealed class FunctionProtocolDiscoveryTests
{
    private static readonly Uri First = new("http://127.0.0.1:8080");
    private sealed class Clock : TimeProvider
    {
        internal long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"HttpTransport":{}}""")]
    [InlineData("""{"HttpTransport":{"Protocol":"Auto"}}""")]
    public void Default_transport_uses_auto_and_allows_multiple_http2_connections(string? json)
    {
        var annotations = new Dictionary<string, string>();
        if (json is not null) annotations["SlimFaas/Configuration"] = json;
        FunctionHttpTransport transport = FunctionMetadataParser.Parse(annotations, "worker").Configuration.HttpTransport;
        Assert.Equal(FunctionHttpProtocol.Auto, transport.Protocol);
        Assert.True(transport.EnableMultipleHttp2Connections);
        Assert.Equal(int.MaxValue, transport.MaxConnectionsPerServer);
    }

    [Fact]
    public async Task Replicas_share_detection_by_function_name_and_expire_independently()
    {
        var clock = new Clock();
        int calls = 0;
        var cache = new FunctionProtocolDiscovery(clock, (_, _, _) => Task.FromResult<bool?>(++calls == 1));
        var replica = new Uri("http://127.0.0.2:9090/run");
        Assert.True((await cache.Resolve("worker", First)).Http2);
        Assert.True((await cache.Resolve("worker", replica)).Http2);
        Assert.Equal(1, calls);
        clock.Seconds = 10;
        Assert.False((await cache.Resolve("other", First)).Http2);
        Assert.False((await cache.Resolve("other", replica)).Http2);
        Assert.Equal(2, calls);
        clock.Seconds = 300;
        Assert.False((await cache.Resolve("worker", replica)).Http2);
        Assert.False((await cache.Resolve("other", First)).Http2);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Metrics_share_the_function_protocol_only_on_the_application_port()
    {
        int calls = 0;
        var cache = new FunctionProtocolDiscovery(new Clock(), (_, _, _) => Task.FromResult<bool?>(++calls == 1));
        var pod = new PodInformation("pod", true, true, First.Host, "worker", [First.Port, 9090]);
        var function = new DeploymentInformation("worker", "test", [pod], new(), 1);
        using var health = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:9090/metrics");
        using var exporter = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.2:8080/metrics");
        foreach (HttpRequestMessage request in new[] { health, exporter })
        {
            await MetricsScrapingWorker.ApplyFunctionProtocolAsync(request, function, cache, CancellationToken.None);
            Assert.Equal(HttpVersion.Version11, request.Version);
        }
        Assert.Equal(0, calls);
        await cache.Resolve("worker", new Uri("http://127.0.0.3:8080"));
        using var application = new HttpRequestMessage(HttpMethod.Get, new Uri(First, "/metrics"));
        await MetricsScrapingWorker.ApplyFunctionProtocolAsync(application, function, cache, CancellationToken.None);
        Assert.Equal(HttpVersion.Version20, application.Version);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, application.VersionPolicy);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Transient_failures_are_short_lived_and_waiters_can_cancel_independently()
    {
        var clock = new Clock();
        var completion = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var cache = new FunctionProtocolDiscovery(clock, (_, _, token) =>
        {
            if (++calls == 1) throw new IOException("reset before SETTINGS");
            return completion.Task.WaitAsync(token);
        });
        Assert.Null((await cache.Resolve("worker", First)).Http2);
        clock.Seconds = 5;
        using var cancellation = new CancellationTokenSource();
        Task<H2cProtocolCache.Observation> first = cache.Resolve("worker", First).WaitAsync(cancellation.Token);
        Task<H2cProtocolCache.Observation> second = cache.Resolve("worker", new Uri("http://127.0.0.2:9090"));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        completion.SetResult(true);
        Assert.True((await second).Http2);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Discovery_skips_unavailable_pods_and_only_forgets_removed_functions()
    {
        List<string> probedHosts = [];
        var discovery = new FunctionProtocolDiscovery(new Clock(), (host, _, _) =>
        {
            probedHosts.Add(host);
            return Task.FromResult<bool?>(true);
        });
        var pod = new PodInformation("ready", true, true, First.Host, "worker", [First.Port]);
        var worker = new DeploymentInformation("worker", "test",
            [pod with { IsTerminating = true, Ip = "127.0.0.2" }, pod with { EndpointUrl = "https://example.test" }, pod],
            new(), 1);
        var other = new DeploymentInformation("other", "test",
            [pod with { Ip = "127.0.0.3", DeploymentName = "other" }], new(), 1);
        var options = new SlimFaasOptions();

        discovery.Update(new([worker, other], new(1, []), []), options, "test");
        Assert.Equal([First.Host, "127.0.0.3"], probedHosts);
        discovery.Update(new([worker], new(1, []), []), options, "test");
        Assert.True((await discovery.Resolve("worker", First)).Http2);
        Assert.True((await discovery.Resolve("other", First)).Http2);
        Assert.Equal([First.Host, "127.0.0.3", First.Host], probedHosts);
    }

    [Fact]
    public async Task Readiness_probes_one_replica_and_keeps_the_result_until_function_removal()
    {
        int calls = 0;
        var cache = new FunctionProtocolDiscovery(new Clock(), (_, _, _) => Task.FromResult<bool?>(++calls == 1));
        var pod = new PodInformation("pod", true, true, First.Host, "worker", [First.Port]) { Uid = "original" };
        var function = new DeploymentInformation("worker", "test", [pod], new(), 1);
        void Sync(params DeploymentInformation[] functions) =>
            cache.Update(new DeploymentsInformations(functions, new(1, []), []), new SlimFaasOptions(), "test");
        Sync(function with { Pods = [pod with { Ready = false }] },
            function with { PodType = PodType.WebSocket },
            function with { Configuration = new() { HttpTransport = new() { Protocol = FunctionHttpProtocol.Http11 } } },
            function with { Configuration = new() { HttpTransport = new() { UseTls = true } } });
        Assert.Equal(0, calls);
        Sync(function with { Pods = [pod, pod with { Ip = "127.0.0.2", Uid = "replica" }] });
        Assert.Equal(1, calls);
        Task<H2cProtocolCache.Observation> original = cache.Resolve("worker", First);
        Assert.True((await original).Http2);
        Sync(function with { Pods = [pod with { ResourceVersion = "updated" }] });
        Assert.Equal(1, calls);
        Sync(function with { Pods = [], Replicas = 0 });
        Sync(function with { Pods = [pod with { Uid = "replacement", Ip = "127.0.0.3" }] });
        Assert.Same(original, cache.Resolve("worker", First));
        Assert.Equal(1, calls);
        Sync();
        Sync(function);
        cache.Cache.Forget("worker", original);
        Assert.False((await cache.Resolve("worker", First)).Http2);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("000000040000000000", true)]
    [InlineData("485454502F312E3120", false)]
    [InlineData("000000040100000000", null)]
    [InlineData("000000040000000001", null)]
    [InlineData("000000000000000000", null)]
    [InlineData("000001040000000000", null)]
    [InlineData("000006040000000000000500000001", null)]
    [InlineData("000006040000000000000500004000", true)]
    public async Task Probe_never_sends_business_headers_and_requires_valid_settings(string reply, bool? expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<bool?> result = H2cProbe.DetectAsync(First.Host, port, token);
        using TcpClient connection = await listener.AcceptTcpClientAsync(token);
        using NetworkStream stream = connection.GetStream();
        byte[] preface = new byte[33];
        await stream.ReadExactlyAsync(preface, token);
        Assert.Equal("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray(), preface[..24]);
        Assert.Equal(Convert.FromHexString("000000040000000000"), preface[24..]);
        await stream.WriteAsync(Convert.FromHexString(reply), token);
        Assert.Equal(expected, await result);
        if (expected is true)
        {
            byte[] ack = new byte[9];
            await stream.ReadExactlyAsync(ack, token);
            Assert.Equal(Convert.FromHexString("000000040100000000"), ack);
        }
        Assert.Equal(0, await stream.ReadAsync(new byte[1], token));
    }
}
