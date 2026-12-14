using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SlimFaas.Endpoints;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using SlimFaas.WebSocket;

namespace SlimFaas.Tests;

public sealed class FunctionHttpTransportTests
{
    private static readonly FunctionHttpTransport H2c = new() { Protocol = FunctionHttpProtocol.H2c };

    [Theory]
    [InlineData("Http11", 1, HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData("Http2OrLower", 2, HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData("Http2", 2, HttpVersionPolicy.RequestVersionExact)]
    [InlineData("H2c", 2, HttpVersionPolicy.RequestVersionExact)]
    public void Metadata_selects_the_request_version(string protocol, int major, HttpVersionPolicy policy)
    {
        var metadata = FunctionMetadataParser.Parse(new Dictionary<string, string>
        {
            ["SlimFaas/Configuration"] = $$$"""
                {"HttpTransport":{"Protocol":"{{{protocol}}}","EnableMultipleHttp2Connections":true,"MaxConnectionsPerServer":3}}
                """
        }, "worker");
        var settings = metadata.Configuration.HttpTransport;
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(protocol == "H2c" ? "http://localhost" : "https://localhost"));
        settings.Apply(request);
        Assert.Equal(major, request.Version.Major);
        Assert.Equal(policy, request.VersionPolicy);
        Assert.Equal(3, settings.MaxConnectionsPerServer);
        Assert.True(settings.EnableMultipleHttp2Connections);
    }

    [Theory]
    [InlineData("""{"Protocol":"Http3"}""")]
    [InlineData("""{"MaxConnectionsPerServer":0}""")]
    [InlineData("""{"Protocol":99}""")]
    [InlineData("""{"Protocol":"H2c","UseTls":true}""")]
    public void Invalid_settings_fail_metadata_validation(string json)
    {
        Assert.Throws<FormatException>(() => FunctionMetadataParser.Parse(new Dictionary<string, string>
        {
            ["SlimFaas/Configuration"] = "{\"HttpTransport\":" + json + "}"
        }, "worker"));
    }

    [Theory]
    [InlineData(FunctionHttpProtocol.Http2, "http://localhost")]
    [InlineData(FunctionHttpProtocol.H2c, "https://localhost")]
    public void Strict_protocols_reject_wrong_scheme_before_transport(FunctionHttpProtocol protocol, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(url));
        Assert.Throws<HttpRequestException>(() => new FunctionHttpTransport { Protocol = protocol }.Apply(request));
    }

    [Fact]
    public void Application_listeners_cannot_override_raft_or_websocket()
    {
        int[] declared = [5000, 5001, 5003, 3262];
        ApplicationHttpListeners.Validate(new SlimFaasOptions { H2cPorts = [5000], HttpsPorts = [5001] }, declared, 3262);
        foreach (int port in new[] { 3262, 5003, 5002, 5000 })
        {
            Assert.Throws<InvalidOperationException>(() => ApplicationHttpListeners.Validate(
                new SlimFaasOptions { H2cPorts = [port], HttpsPorts = [5000] }, declared, 3262));
        }
    }

    [Theory]
    [InlineData(FunctionHttpProtocol.Http11, false, 1)]
    [InlineData(FunctionHttpProtocol.Http2OrLower, false, 1)]
    [InlineData(FunctionHttpProtocol.Http2OrLower, true, 2)]
    [InlineData(FunctionHttpProtocol.Http2, true, 2)]
    [InlineData(FunctionHttpProtocol.Http2, false, 0)]
    [InlineData(FunctionHttpProtocol.Http2OrLower, true, 2, true)]
    public async Task Tls_negotiates_before_sending_a_post(FunctionHttpProtocol protocol, bool h2, int expected, bool resetAfterBody = false)
    {
        using var key = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(server =>
        {
            server.ConfigureHttpsDefaults(options => options.ServerCertificate = certificate);
            server.Listen(IPAddress.Loopback, 0, listen =>
            {
                ApplicationHttpListeners.Configure(listen, false, true);
                if (!h2) listen.Protocols = HttpProtocols.Http1;
            });
        });
        await using var target = builder.Build();
        int calls = 0;
        target.MapPost("/run", async (HttpContext context) =>
        {
            await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
            Interlocked.Increment(ref calls);
            if (resetAfterBody)
                context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResetFeature>()?.Reset(13); // HTTP_1_1_REQUIRED
            return Results.Text(context.Request.Protocol);
        });
        await target.StartAsync();
        using var http = new HttpClient(new FunctionHttpHandler(true));
        var sender = Sender(http, target.Urls.Single().Replace("https://", "http://", StringComparison.Ordinal));
        var settings = new SlimFaasSyncConfiguration { Transport = new() { Protocol = protocol, UseTls = true } };
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        using var body = new MemoryStream([1, 2, 3]);
        context.Request.Body = body;
        context.Request.ContentLength = body.Length;
        if (expected == 0 || resetAfterBody)
        {
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => sender.SendHttpRequestSync(context, "worker", "run", "", settings));
            Assert.Equal(resetAfterBody ? 1 : 0, calls);
        }
        else
        {
            using var response = await sender.SendHttpRequestSync(context, "worker", "run", "", settings);
            Assert.Equal(expected, response.Version.Major);
            Assert.Equal(expected == 2 ? "HTTP/2" : "HTTP/1.1", await response.Content.ReadAsStringAsync());
            Assert.Equal(1, calls);
        }
    }

    [Fact]
    public async Task Queued_publish_and_stream_deliveries_use_h2c_and_keep_ids_on_retry()
    {
        var calls = new List<string>();
        await using var target = Server();
        target.MapPost("/run", (HttpContext context) =>
        {
            calls.Add($"{context.Request.Protocol} {context.Request.Headers["SlimFaas-Element-Id"]} {context.Request.Headers["X-Hop"]}");
            return Results.StatusCode(calls.Count == 1 ? 503 : 204);
        });
        await target.StartAsync();
        using var http = new HttpClient(new FunctionHttpHandler(false));
        string url = target.Urls.Single();
        var sender = Sender(http, url);
        var request = new CustomRequest([new("Connection", ["X-Hop"]), new("x-hop", ["secret"]),
            new("SlimFaas-Element-Id", ["stable"])], [1], "worker", "run", "POST", "");
        var settings = new SlimFaasDefaultConfiguration { Transport = H2c, TimeoutRetries = [0] };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var publish = await sender.SendHttpRequestAsync(request, settings, url, cancellation);
        using var queued = await sender.SendHttpRequestAsync(request, settings, url, cancellation, activityQueueName: "worker");
        using var stream = await sender.SendStreamHttpRequestAsync(request, settings, url, cancellation, "127.0.0.1");
        Assert.All(new[] { publish, queued, stream }, response => Assert.Equal(HttpStatusCode.NoContent, response.StatusCode));
        Assert.Equal(4, calls.Count);
        Assert.All(calls, call => Assert.Equal("HTTP/2 stable ", call));
    }

    [Fact]
    public async Task Peer_stream_limits_open_additional_connections_up_to_the_configured_cap()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = Server(1);
        target.MapGet("/run", async context =>
        {
            context.Response.Headers["X-Connection"] = context.Connection.Id;
            await context.Response.WriteAsync("A", context.RequestAborted);
            await release.Task.WaitAsync(context.RequestAborted);
            await context.Response.WriteAsync("B", context.RequestAborted);
        });
        await target.StartAsync(deadline.Token);
        using var http = new HttpClient(new FunctionHttpHandler(false));
        var sender = Sender(http, target.Urls.Single());
        var settings = new SlimFaasSyncConfiguration
        {
            Transport = H2c with { EnableMultipleHttp2Connections = true, MaxConnectionsPerServer = 2 }
        };
        Task<HttpResponseMessage> Open() => sender.SendHttpRequestSync(Get(deadline.Token), "worker", "run", "", settings);
        try
        {
            using var first = await Open();
            using var second = await Open();
            string[] ids = [Connection(first), Connection(second)];
            Assert.NotEqual(ids[0], ids[1]);
            var pending = Open();
            await Assert.ThrowsAsync<TimeoutException>(() => pending.WaitAsync(TimeSpan.FromMilliseconds(250)));
            release.SetResult();
            using var third = await pending;
            Assert.Contains(Connection(third), ids);
            Assert.Equal("AB", await third.Content.ReadAsStringAsync(deadline.Token));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Multiplexed_sse_is_incremental_and_cancellation_and_truncation_are_isolated()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var truncate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        await using var target = Server();
        target.MapGet("/{path}", async context =>
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers["X-Connection"] = context.Connection.Id;
            await context.Response.WriteAsync("id: 1\ndata: A\n\n", context.RequestAborted);
            if (context.Request.Path == "/cancel")
            {
                using var registration = context.RequestAborted.Register(() => cancelled.TrySetResult());
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            else if (context.Request.Path == "/partial")
            {
                Interlocked.Increment(ref attempts);
                await truncate.Task.WaitAsync(context.RequestAborted);
                context.Abort();
            }
            else
            {
                await release.Task.WaitAsync(context.RequestAborted);
                await context.Response.WriteAsync("id: 2\ndata: B\n\n", context.RequestAborted);
            }
        });
        await target.StartAsync(token);
        await using var proxy = await StartProxyAsync(target, H2c, token);
        using var client = Client(proxy);
        try
        {
            using var first = await client.GetAsync("/function/worker/cancel", HttpCompletionOption.ResponseHeadersRead, token);
            using var other = await client.GetAsync("/function/worker/other", HttpCompletionOption.ResponseHeadersRead, token);
            using var partial = await client.GetAsync("/function/worker/partial", HttpCompletionOption.ResponseHeadersRead, token);
            Assert.Equal(HttpVersion.Version20, other.Version);
            Assert.Equal(Connection(first), Connection(other));
            Assert.Equal(Connection(first), Connection(partial));
            Assert.Equal(first.Headers.GetValues("X-Downstream").Single(), other.Headers.GetValues("X-Downstream").Single());
            using var reader = new StreamReader(await other.Content.ReadAsStreamAsync(token));
            Assert.Equal("id: 1", await reader.ReadLineAsync(token));
            first.Dispose();
            await cancelled.Task.WaitAsync(token);
            truncate.SetResult();
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => partial.Content.ReadAsStringAsync(token));
            Assert.Equal(1, attempts);
            release.SetResult();
            Assert.Equal("data: A\n\nid: 2\ndata: B\n\n", await reader.ReadToEndAsync(token));
        }
        finally { truncate.TrySetResult(); release.TrySetResult(); }
    }

    [Fact]
    public async Task Async_capture_survives_reader_disconnect_and_replays_original_SSE_on_the_same_connection()
    {
        // This fixture supplies the application replay store. Exercise both real SendClient
        // paths without assuming that a queued HTTP 202 creates a response log.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        byte[] first = "id: 1\ndata: first\n\n"u8.ToArray();
        byte[] last = "id: 2\ndata: last\n\n"u8.ToArray();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captured = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int executions = 0;
        await using var target = Server();
        target.MapPost("/producer", async context =>
        {
            Interlocked.Increment(ref executions);
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers["X-Connection"] = context.Connection.Id;
            await context.Response.Body.WriteAsync(first, context.RequestAborted);
            await finish.Task.WaitAsync(context.RequestAborted);
            await context.Response.Body.WriteAsync(last, context.RequestAborted);
        });
        using var http = new HttpClient(new FunctionHttpHandler(false));
        byte[] prefix = new byte[first.Length];
        target.MapGet("/replay", async context =>
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers["X-Connection"] = context.Connection.Id;
            if (context.Request.Headers["Last-Event-ID"] != "1")
                await context.Response.Body.WriteAsync(prefix, context.RequestAborted);
            await context.Response.Body.WriteAsync(await captured.Task.WaitAsync(context.RequestAborted), context.RequestAborted);
        });
        await target.StartAsync(token);
        var sender = Sender(http, target.Urls.Single());
        using var producer = await sender.SendHttpRequestAsync(new CustomRequest([], [], "worker", "producer", "POST", ""),
            new SlimFaasDefaultConfiguration { Transport = H2c }, cancellationToken: deadline);
        Assert.Equal(HttpVersion.Version20, producer.Version);
        await using var upstream = await producer.Content.ReadAsStreamAsync(token);
        await upstream.ReadExactlyAsync(prefix, token);
        Assert.Equal(first, prefix);
        await using var proxy = await StartProxyAsync(target, H2c, token, sender: sender);
        using var client = Client(proxy);
        const string url = "/function/worker/replay";
        try
        {
            using var disappearing = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            using var live = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            Assert.Equal(Connection(producer), Connection(disappearing));
            Assert.Equal(Connection(producer), Connection(live));
            disappearing.Dispose();
            finish.SetResult();
            var suffix = new byte[last.Length];
            await upstream.ReadExactlyAsync(suffix, token);
            Assert.Equal(0, await upstream.ReadAsync(new byte[1], token));
            captured.SetResult(suffix);
            Assert.Equal(first.Concat(last), await live.Content.ReadAsByteArrayAsync(token));
            client.DefaultRequestHeaders.Add("Last-Event-ID", "1");
            Assert.Equal(last, await client.GetByteArrayAsync(url, token));
            Assert.Equal(1, executions);
        }
        finally { finish.TrySetResult(); captured.TrySetCanceled(token); }
    }

    [Fact]
    public async Task H2c_upload_and_download_cross_the_proxy_before_the_producer_finishes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = Server();
        target.MapPost("/upload", async context =>
        {
            var buffer = new byte[1];
            await context.Request.Body.ReadExactlyAsync(buffer, context.RequestAborted);
            received.SetResult();
            await context.Request.Body.CopyToAsync(context.Response.Body, context.RequestAborted);
        });
        await target.StartAsync(token);
        await using var proxy = await StartProxyAsync(target, H2c, token);
        using var client = Client(proxy);
        byte[] tail = RandomNumberGenerator.GetBytes(256 * 1024);
        using var body = new UploadContent(received.Task, tail, token);
        using var response = await client.PostAsync("/function/worker/upload", body, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(tail, await response.Content.ReadAsByteArrayAsync(token));
    }

    [Fact]
    public async Task Http11_default_strips_connection_tokens_and_never_follows_a_redirect()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        int calls = 0;
        await using var target = Server(http2: false);
        target.MapPost("/run", (HttpContext context) =>
        {
            Interlocked.Increment(ref calls);
            context.Response.Headers.Connection = "X-Secret";
            context.Response.Headers["X-Secret"] = "hidden";
            context.Response.Headers["X-Observed"] = context.Request.Protocol;
            if (context.Request.Headers.ContainsKey("X-Hop")) return Results.BadRequest();
            return Results.Redirect("/run", preserveMethod: true);
        });
        await target.StartAsync(token);
        await using var proxy = await StartProxyAsync(target, new(), token, http2: false);
        using var client = Client(proxy, http2: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/function/worker/run") { Content = new StringContent("body") };
        request.Headers.Connection.Add("x-hop");
        request.Headers.Add("X-Hop", "hidden");
        using var response = await client.SendAsync(request, token);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal("HTTP/1.1", response.Headers.GetValues("X-Observed").Single());
        Assert.False(response.Headers.Contains("X-Secret"));
        Assert.Empty(response.Headers.Connection);
        Assert.Equal(1, calls);
    }

    private sealed class UploadContent(Task received, byte[] tail, CancellationToken token) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(new byte[] { 1 }, token);
            await stream.FlushAsync(token);
            await received.WaitAsync(token);
            await stream.WriteAsync(tail, token);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static string Connection(HttpResponseMessage response) => response.Headers.GetValues("X-Connection").Single();

    private static DefaultHttpContext Get(CancellationToken token)
    {
        var context = new DefaultHttpContext { RequestAborted = token };
        context.Request.Method = "GET";
        return context;
    }

    private static SendClient Sender(HttpClient http, string url) => new(http, NullLogger<SendClient>.Instance,
        Microsoft.Extensions.Options.Options.Create(new SlimFaasOptions { BaseFunctionUrl = url }),
        Mock.Of<INamespaceProvider>(), new NetworkActivityTracker());

    private static HttpClient Client(WebApplication proxy, bool http2 = true) => new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false
    })
    {
        BaseAddress = new Uri(proxy.Urls.Single()),
        DefaultRequestVersion = http2 ? HttpVersion.Version20 : HttpVersion.Version11,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
    };

    private static WebApplication Server(int streams = 100, bool http2 = true, Action<IServiceCollection>? services = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.Http2.MaxStreamsPerConnection = streams;
            server.Listen(IPAddress.Loopback, 0, listen => ApplicationHttpListeners.Configure(listen, http2, false));
        });
        services?.Invoke(builder.Services);
        return builder.Build();
    }

    private static async Task<WebApplication> StartProxyAsync(WebApplication target, FunctionHttpTransport transport,
        CancellationToken token, bool http2 = true, ISendClient? sender = null)
    {
        var ports = new List<int>();
        var deployment = new DeploymentInformation("worker", "default",
            [new PodInformation("worker", true, true, "127.0.0.1", "worker")],
            new SlimFaasConfiguration { HttpTransport = transport }, 1, EndpointReady: true);
        var deployments = new DeploymentsInformations([deployment], new(1, []), []);
        var proxy = Server(http2: http2, services: services =>
        {
            services.AddSingleton(Mock.Of<IReplicasService>(replicas => replicas.Deployments == deployments));
            services.AddSingleton(Mock.Of<ISlimFaasPorts>(listener => listener.Ports == ports));
            services.AddSingleton<HistoryHttpMemoryService>();
            services.AddSingleton<NetworkActivityTracker>();
            services.AddSingleton(Mock.Of<IWebSocketFunctionRepository>());
            services.AddSingleton(Mock.Of<IWebSocketSendClient>());
            services.AddSingleton(Mock.Of<IJobService>());
            services.AddSingleton(_ => new HttpClient(new FunctionHttpHandler(false)));
            services.AddSingleton<ISendClient>(sp => sender ?? Sender(sp.GetRequiredService<HttpClient>(), target.Urls.Single()));
        });
        proxy.Use((context, next) =>
        {
            context.Response.Headers["X-Downstream"] = context.Connection.Id;
            return next(context);
        });
        proxy.MapSyncFunctionEndpoints();
        await proxy.StartAsync(token);
        ports.Add(new Uri(proxy.Urls.Single()).Port);
        return proxy;
    }
}
