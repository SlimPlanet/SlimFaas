using System.Net;
using System.Net.Sockets;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using Destination = SlimFaas.FunctionProtocolDiscovery.Destination;

namespace SlimFaas.Tests;

public sealed class FunctionProtocolDiscoveryTests
{
    private static readonly Destination First = new("127.0.0.1", 8080);
    private sealed class Clock : TimeProvider
    {
        internal long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Fact]
    public void Missing_configuration_and_empty_transport_default_to_auto()
    {
        foreach (var json in new[] { "{}", """{"HttpTransport":{}}""", """{"HttpTransport":{"Protocol":"Auto"}}""" })
        {
            var metadata = FunctionMetadataParser.Parse(new Dictionary<string, string>
            {
                ["SlimFaas/Configuration"] = json
            }, "worker");
            Assert.Equal(FunctionHttpProtocol.Auto, metadata.Configuration.HttpTransport.Protocol);
        }
    }

    [Fact]
    public async Task Each_origin_keeps_its_own_result_until_expiry()
    {
        var clock = new Clock();
        int calls = 0;
        var cache = new FunctionProtocolDiscovery(clock, (_, port, _) =>
        {
            calls++;
            return Task.FromResult<bool?>(port == First.Port);
        });
        var other = First with { Port = 8081 };
        Assert.True((await cache.Resolve(First)).Http2);
        Assert.False((await cache.Resolve(other)).Http2);
        clock.Seconds = 299;
        Assert.True((await cache.Resolve(First)).Http2);
        Assert.False((await cache.Resolve(other)).Http2);
        Assert.Equal(2, calls);
        clock.Seconds++;
        Assert.True((await cache.Resolve(First)).Http2);
        Assert.False((await cache.Resolve(other)).Http2);
        Assert.Equal(4, calls);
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
        Assert.Null((await cache.Resolve(First)).Http2);
        clock.Seconds = 5;
        using var cancellation = new CancellationTokenSource();
        var first = cache.Resolve(First).WaitAsync(cancellation.Token);
        var second = cache.Resolve(First);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        completion.SetResult(true);
        Assert.True((await second).Http2);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Readiness_warms_only_cleartext_auto_and_pod_identity_changes_invalidate_it()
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
        Sync(function);
        Assert.Equal(1, calls);
        var original = cache.Resolve(First);
        Assert.True((await original).Http2);
        Sync(function with { Pods = [pod with { ResourceVersion = "updated" }] });
        Assert.Equal(1, calls);
        Sync(function with { Pods = [pod with { Uid = "replacement" }] });
        cache.Forget(First, original);
        Assert.False((await cache.Resolve(First)).Http2);
        Assert.Equal(2, calls);
        Sync();
        Assert.False((await cache.Resolve(First)).Http2);
        Assert.Equal(3, calls);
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
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var result = H2cProbe.DetectAsync(First.Host, port, token);
        using var connection = await listener.AcceptTcpClientAsync(token);
        using var stream = connection.GetStream();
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
