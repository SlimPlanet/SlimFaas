using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Prometheus;

namespace FibonacciSample;

internal static class AdmissionTour
{
    internal static void MapAdmissionTour(this WebApplication app, IMetricFactory? metrics = null)
    {
        if (!app.Configuration.GetValue<bool>("AdmissionTour")) return;
        metrics ??= Metrics.DefaultFactory;
        metrics.CreateGauge("application_max_concurrency", "Total available worker slots.").Set(7);
        var depth = metrics.CreateGauge("worker_queue_depth", "Requests executing in the demo worker.");
        var cache = metrics.CreateGauge("demo_kv_cache_blocks", "Simulated KV cache blocks held by active chat streams on this worker.");
        // Native Local replicas can share a host name and IP address.
        string worker = Guid.NewGuid().ToString("N")[..8];
        app.MapGet("/tour/events", (HttpContext context) => StreamAsync(context, depth, worker));
        app.MapPost("/v1/chat/completions", (HttpContext context) => StreamAsync(context, depth, worker, cache));
    }

    private static async Task StreamAsync(HttpContext context, Gauge depth, string worker, Gauge? cache = null)
    {
        bool chat = cache is not null;
        int blocks = 0;
        if (chat)
        {
            if (context.Request.Query.TryGetValue("kvBlocks", out var value) &&
                (!int.TryParse(value, out blocks) || blocks is < 1 or > 100))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("kvBlocks must be between 1 and 100.", context.RequestAborted);
                return;
            }
            await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
        }
        if (int.TryParse(context.Request.Query["status"], out int status) && status is 401 or 429)
        {
            context.Response.StatusCode = status;
            context.Response.Headers.RetryAfter = "3";
            await context.Response.WriteAsync("upstream error", context.RequestAborted);
            return;
        }
        using var active = depth.TrackInProgress();
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers["X-Worker-Protocol"] = context.Request.Protocol;
        context.Response.Headers["X-Demo-Worker"] = worker;
        cache?.Inc(blocks);
        try
        {
            await WriteEventsAsync(context, chat, blocks);
        }
        finally
        {
            cache?.Dec(blocks);
        }
    }

    private static async Task WriteEventsAsync(HttpContext context, bool chat, int blocks)
    {
        await context.Response.WriteAsync(chat
            ? "data: {\"id\":\"chatcmpl-demo\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"}}]}\n\n"
            : "event: ready\ndata: hello\n\n", context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
        if (context.Request.Query["truncate"] == "true")
        {
            await Task.Delay(150, context.RequestAborted);
            context.Abort();
            return;
        }
        int delay = int.TryParse(context.Request.Query["delay"], out int ms) ? Math.Clamp(ms, 0, 30000) : 1000;
        if (blocks > 0)
        {
            await Task.Delay(delay / 2, context.RequestAborted);
            await context.Response.WriteAsync(
                "data: {\"id\":\"chatcmpl-demo\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\" from SlimFaas\"},\"finish_reason\":\"stop\"}]}\n\n",
                context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            delay -= delay / 2;
        }
        await Task.Delay(delay, context.RequestAborted);
        await context.Response.WriteAsync(chat ? "data: [DONE]\n\n" : "data: done\n\n", context.RequestAborted);
    }
}
