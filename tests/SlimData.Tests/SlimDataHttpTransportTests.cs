using System.IO.Pipelines;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SlimData.Tests;

public sealed class SlimDataHttpTransportTests
{
    [Theory]
    [InlineData("/", "HTTP/2", true, 505)]
    [InlineData("/SlimData/protocol", "HTTP/2", true, 505)]
    [InlineData("/SlimData/members/announce", "HTTP/2", false, 505)]
    [InlineData("/slimdata/MEMBERS/announce/", "HTTP/2", false, 505)]
    [InlineData("/", "HTTP/1.1", true, 200)]
    [InlineData("/SlimData/members/announce", "HTTP/1.1", false, 200)]
    [InlineData("/SlimData/CommandBatch", "HTTP/2", false, 200)]
    [InlineData("/SlimData/protocol", "HTTP/2", false, 200)]
    [InlineData("/cluster/files/example", "HTTP/2", false, 200)]
    public async Task Raft_and_membership_require_http11_before_dispatch(string path, string protocol, bool rpc, int status)
    {
        var context = new DefaultHttpContext();
        context.Request.Protocol = protocol;
        context.Request.Path = path;
        if (rpc) context.Request.Headers["X-Raft-Message-Type"] = "AppendEntries";
        bool dispatched = false;
        await Startup.RequireRaftHttp11(context, _ =>
        {
            dispatched = true;
            return Task.CompletedTask;
        });
        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(status == 200, dispatched);
    }

    [Theory]
    [InlineData("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n", true)]
    [InlineData("POST /raft HTTP/1.1\r\n", false)]
    [InlineData("GET /SlimData/protocol HTTP/1.1\r\n", false)]
    public async Task Protocol_selection_preserves_a_fragmented_preface_or_method(string data, bool http2)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pipe = new Pipe();
        byte[] bytes = System.Text.Encoding.ASCII.GetBytes(data);
        await pipe.Writer.WriteAsync(bytes.AsMemory(0, 1), timeout.Token);
        ValueTask<bool> decision = SlimDataListener.HasHttp2PrefaceAsync(pipe.Reader, timeout.Token);
        await pipe.Writer.WriteAsync(bytes.AsMemory(1), timeout.Token);
        Assert.Equal(http2, await decision);
        ReadResult buffer = await pipe.Reader.ReadAsync(timeout.Token);
        Assert.True(new System.Buffers.SequenceReader<byte>(buffer.Buffer).IsNext(bytes));
        pipe.Reader.AdvanceTo(buffer.Buffer.End);
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
    }

    [Fact]
    public async Task Data_clients_prefer_h2c_and_raft_uses_http11_on_the_same_socket_with_legacy_peer_fallback()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        CancellationToken token = timeout.Token;
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IConnectionListenerFactory, SlimDataListener.Factory>();
        builder.WebHost.ConfigureKestrel(server =>
        {
            SlimDataListener.Listen(server, 0, IPAddress.Loopback);
            server.Listen(IPAddress.Loopback, 0, options => options.Protocols = HttpProtocols.Http1);
        });
        await using WebApplication app = builder.Build();
        int posts = 0;
        app.Run(context =>
        {
            if (context.Request.Method == "POST") Interlocked.Increment(ref posts);
            return context.Response.WriteAsync(context.Request.Protocol);
        });
        await app.StartAsync(token);
        string[] addresses = app.Urls.Where(url => url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, addresses.Length);
        IConfigurationRoot configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration).AddLogging();
        new Startup(configuration).ConfigureServices(services);
        services.AddHttpClient("test-batches").PreferSlimDataHttp2();
        await using ServiceProvider provider = services.BuildServiceProvider();
        IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();
        using HttpClient raft = factory.CreateClient("RaftClient");
        Assert.Equal(HttpVersion.Version11, raft.DefaultRequestVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, raft.DefaultVersionPolicy);
        Assert.Equal("HTTP/1.1", await raft.GetStringAsync(addresses[0], token));
        foreach (string name in new[] { "test-batches", "ClusterFilesTransfer", SlimDataProtocolClient.HttpClientName })
        {
            using HttpClient client = factory.CreateClient(name);
            Assert.Equal(HttpVersion.Version20, client.DefaultRequestVersion);
            Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, client.DefaultVersionPolicy);
            using HttpResponseMessage response = await client.PostAsync(addresses[0], null, token);
            Assert.Equal(HttpVersion.Version20, response.Version);
            Assert.Equal("HTTP/2", await response.Content.ReadAsStringAsync(token));
            using HttpResponseMessage fallback = await client.PostAsync(addresses[1], null, token);
            Assert.Equal(HttpVersion.Version11, fallback.Version);
            Assert.Equal("HTTP/1.1", await fallback.Content.ReadAsStringAsync(token));
            Assert.Equal("HTTP/2", await client.GetStringAsync(addresses[0], token));
        }
        Assert.Equal(6, posts);
        Assert.Equal("HTTP/1.1", await raft.GetStringAsync(addresses[0], token));
    }
}
