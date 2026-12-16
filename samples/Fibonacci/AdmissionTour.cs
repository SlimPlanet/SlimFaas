using Prometheus;

namespace FibonacciSample;

internal static class AdmissionTour
{
    internal static void MapAdmissionTour(this WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>("AdmissionTour")) return;
        Metrics.CreateGauge("application_max_concurrency", "Total available worker slots.").Set(7);
        var depth = Metrics.CreateGauge("worker_queue_depth", "Requests executing in the demo worker.");
        app.MapGet("/tour/events", (HttpContext context) => StreamAsync(context, depth, false));
        app.MapPost("/v1/chat/completions", (HttpContext context) => StreamAsync(context, depth, true));
    }

    private static async Task StreamAsync(HttpContext context, Gauge depth, bool chat)
    {
        if (chat) await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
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
        await Task.Delay(delay, context.RequestAborted);
        await context.Response.WriteAsync(chat ? "data: [DONE]\n\n" : "data: done\n\n", context.RequestAborted);
    }
}
