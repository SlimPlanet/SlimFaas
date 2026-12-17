using System.Net;
using System.Text;
using FibonacciSample;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Prometheus;

namespace SlimFaas.Tests.Endpoints;

public sealed class TourEndpointTests
{
    private static async Task<WebApplication> StartAdmissionTour(IMetricFactory metrics)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["AdmissionTour"] = "true";
        var app = builder.Build();
        app.MapAdmissionTour(metrics);
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task Chat_streams_share_cache_until_completion_or_disconnect()
    {
        var metrics = Metrics.WithCustomRegistry(Metrics.NewCustomRegistry());
        await using var app = await StartAdmissionTour(metrics);
        var cache = metrics.CreateGauge("demo_kv_cache_blocks", "");
        using var client = app.GetTestClient();
        var depth = metrics.CreateGauge("worker_queue_depth", "");
        async Task WaitForRelease(double blocks, double active)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (cache.Value != blocks || depth.Value != active) await Task.Delay(10, timeout.Token);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions?kvBlocks=90&delay=30000");
        using (var slow = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal("text/event-stream", slow.Content.Headers.ContentType?.MediaType);
            using var reader = new StreamReader(await slow.Content.ReadAsStreamAsync());
            Assert.Contains("Hello", await reader.ReadLineAsync());
            Assert.Equal(90, cache.Value);

            using var other = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions?kvBlocks=5&delay=30000");
            using (var concurrent = await client.SendAsync(other, HttpCompletionOption.ResponseHeadersRead))
            {
                Assert.Equal(slow.Headers.GetValues("X-Demo-Worker"), concurrent.Headers.GetValues("X-Demo-Worker"));
                Assert.Equal(95, cache.Value);
            }
            await WaitForRelease(90, 1);

            using var fast = await client.PostAsync("/v1/chat/completions?kvBlocks=5&delay=1", null);
            string events = await fast.Content.ReadAsStringAsync();
            Assert.Contains(" from SlimFaas", events);
            Assert.EndsWith("data: [DONE]\n\n", events);
            Assert.Equal(90, cache.Value);
        }
        await WaitForRelease(0, 0);
    }

    [Fact]
    public async Task Ordinary_chat_keeps_its_single_chunk_and_uses_no_cache()
    {
        var metrics = Metrics.WithCustomRegistry(Metrics.NewCustomRegistry());
        await using var app = await StartAdmissionTour(metrics);
        using var client = app.GetTestClient();
        using var response = await client.PostAsync("/v1/chat/completions?delay=1", null);
        string body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.EndsWith("data: [DONE]\n\n", body);
        Assert.Equal(0, metrics.CreateGauge("demo_kv_cache_blocks", "").Value);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("101")]
    [InlineData("abc")]
    [InlineData("5&kvBlocks=6")]
    public async Task Invalid_cache_cost_is_rejected_before_streaming(string cost)
    {
        var metrics = Metrics.WithCustomRegistry(Metrics.NewCustomRegistry());
        await using var app = await StartAdmissionTour(metrics);
        using var client = app.GetTestClient();
        using var response = await client.PostAsync("/v1/chat/completions?kvBlocks=" + cost, null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, metrics.CreateGauge("demo_kv_cache_blocks", "").Value);
    }

    private sealed class DependencyHandler(HttpStatusCode status, string ready = "ready",
        HttpStatusCode completionStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        internal List<(string Method, string Path, string Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.PathAndQuery,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(request.Method == HttpMethod.Get ? status : completionStatus)
                { Content = new StringContent(ready) };
        }
    }

    private static Task<IHost> Start(DependencyHandler handler) =>
        new HostBuilder().ConfigureWebHost(builder => builder.UseTestServer().ConfigureServices(services =>
        {
            services.AddRouting();
            services.AddHttpClient("internal").ConfigurePrimaryHttpMessageHandler(() => handler);
        }).Configure(app =>
        {
            app.UseRouting();
            app.UseEndpoints(endpoints => endpoints.MapTourEndpoints("http://slimfaas"));
        })).StartAsync();

    [Fact]
    public async Task Demo_fixture_is_available_without_an_enable_flag()
    {
        using var handler = new DependencyHandler(HttpStatusCode.NotFound);
        using var host = await Start(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/tour/dlq/tour-1")
            { Content = new StringContent("""{"orderId":"sample"}""", Encoding.UTF8, "application/json") };
        request.Headers.Add("SlimFaas-Element-Id", "original");
        using var response = await host.GetTestClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "ready", HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.OK, "not-ready", HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.OK, "ready", HttpStatusCode.OK)]
    public async Task Shared_dependency_controls_replay_and_records_exact_execution(
        HttpStatusCode dependencyStatus, string flag, HttpStatusCode expected)
    {
        using var handler = new DependencyHandler(dependencyStatus, flag);
        using var host = await Start(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/tour/dlq/tour-1")
        {
            Content = new StringContent("""{"orderId":"sample"}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("SlimFaas-Element-Id", "replayed-execution");
        using var response = await host.GetTestClient().SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("/data/sets/tour-1-dlq-ready", handler.Requests[0].Path);
        if (expected == HttpStatusCode.OK)
        {
            Assert.Equal(("POST", "/data/sets/tour-1-dlq-completed?ttl=600000", "replayed-execution"), handler.Requests[1]);
            Assert.Equal("replayed-execution", await response.Content.ReadAsStringAsync());
        }
        else
        {
            Assert.Single(handler.Requests);
        }
    }

    [Fact]
    public async Task Upstream_errors_are_not_reported_as_success_or_expected_missing_dependency()
    {
        using var handler = new DependencyHandler(HttpStatusCode.ServiceUnavailable);
        using var host = await Start(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/tour/dlq/tour-1")
            { Content = new StringContent("""{"orderId":"sample"}""", Encoding.UTF8, "application/json") };
        request.Headers.Add("SlimFaas-Element-Id", "original");
        await Assert.ThrowsAsync<HttpRequestException>(() => host.GetTestClient().SendAsync(request));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("invalid_id", """{"orderId":"sample"}""", true)]
    [InlineData("tour-1", "{}", true)]
    [InlineData("tour-1", """{"orderId":"sample"}""", false)]
    public async Task Invalid_requests_fail_before_accessing_shared_state(string id, string body, bool execution)
    {
        using var handler = new DependencyHandler(HttpStatusCode.OK);
        using var host = await Start(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/tour/dlq/" + id)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (execution) request.Headers.Add("SlimFaas-Element-Id", "original");
        using var response = await host.GetTestClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Failure_to_persist_completion_is_not_success()
    {
        using var handler = new DependencyHandler(HttpStatusCode.OK, completionStatus: HttpStatusCode.ServiceUnavailable);
        using var host = await Start(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/tour/dlq/tour-1")
            { Content = new StringContent("""{"orderId":"sample"}""", Encoding.UTF8, "application/json") };
        request.Headers.Add("SlimFaas-Element-Id", "replayed");
        await Assert.ThrowsAsync<HttpRequestException>(() => host.GetTestClient().SendAsync(request));
        Assert.Equal(2, handler.Requests.Count);
    }
}
