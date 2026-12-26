using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas.Endpoints;

public static class StatusStreamEndpoints
{
    public static void MapStatusStreamEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/status-functions-stream", HandleStream)
            .WithName("StatusFunctionsStream")
            .AddEndpointFilter<HostPortEndpointFilter>();

        // Internal endpoint used by peer SlimFaas nodes to scrape local activity events.
        // Query param: since (unix ms timestamp) — only returns events after that timestamp.
        app.MapGet("/internal/activity-events", HandleActivityEvents)
            .WithName("InternalActivityEvents")
            .AddEndpointFilter<HostPortEndpointFilter>();
    }

    /// <summary>
    /// Returns the local activity events since a given timestamp.
    /// Used by peer nodes to aggregate a global view.
    /// </summary>
    private static IResult HandleActivityEvents(
        HttpContext context,
        [FromServices] NetworkActivityTracker tracker,
        [FromServices] IReplicasService replicasService,
        [FromServices] IJobService jobService,
        [FromServices] ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("StatusStreamEndpoints");
        if (!FunctionEndpointsHelpers.MessageComeFromNamespaceInternal(logger, context, replicasService, jobService))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        long since = 0;
        if (context.Request.Query.TryGetValue("since", out var sinceVal)
            && long.TryParse(sinceVal.FirstOrDefault(), out var parsed))
        {
            since = parsed;
        }

        // Bootstrap relative to the peer's clock, including activity received while
        // the subscription was being established, without replaying its history.
        long watermark = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (context.Request.Query.TryGetValue("windowMs", out var windowValue)
            && long.TryParse(windowValue.FirstOrDefault(), out long windowMs))
            since = watermark - Math.Clamp(windowMs, 0, 60_000);

        var events = tracker.GetLocalSince(since);
        context.Response.Headers["X-Activity-Watermark"] = watermark.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers["X-Activity-Instance"] = tracker.InstanceId;
        // Old workers still get an array. A follower can opt in to the leader's
        // compact snapshot in the same response, without one call per function.
        if (context.Request.Query["scaling"] == "true" && ScalingEndpoints.IsPeerRequest(context, replicasService) &&
            context.RequestServices.GetService<StatusLeader>()?.LocalScaling() is { } summaries)
            return Results.Json(new PeerActivityFrame(events, summaries), StatusStreamSerializerContext.Default.PeerActivityFrame);
        return Results.Json(events, StatusStreamSerializerContext.Default.ListNetworkActivityEvent);
    }

    private static async Task HandleStream(
        HttpContext context,
        [FromServices] NetworkActivityTracker tracker,
        [FromServices] IStatusStreamSnapshotCache snapshotCache,
        [FromServices] IOptions<SlimFaasOptions> slimFaasOptions,
        [FromServices] ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("StatusStreamEndpoints");
        var ct = context.RequestAborted;
        var deadLetters = context.RequestServices.GetService<SlimFaas.DeadLetters.IDeadLetterService>();
        bool includeDeadLetters = deadLetters?.FrontEnabled == true && deadLetters.CanAccess(context);
        bool includeActivity = !string.Equals(context.Request.Query["activity"], "false", StringComparison.OrdinalIgnoreCase);
        Channel<NetworkActivityEvent> channel;
        ChannelReader<NetworkActivityEvent> reader;
        bool subscribed;
        if (includeActivity) subscribed = tracker.TrySubscribe(out reader, out channel);
        else
        {
            channel = Channel.CreateBounded<NetworkActivityEvent>(1);
            reader = channel.Reader;
            subscribed = tracker.TryReserveStreamClient();
        }
        if (!subscribed)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.Response.WriteAsync("Too many status stream clients.", ct);
            return;
        }

        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        try
        {
            // Send initial full state
            await context.Response.WriteAsync(await SlimFaas.Streams.StreamObservation.ProjectAsync(context,
                await snapshotCache.GetStateFrameAsync(includeActivity, includeDeadLetters, ct), ct), ct);
            await context.Response.Body.FlushAsync(ct);

            // Then send periodic full state + activity events.
            // Activity is event-driven to avoid waiting for the next state tick under bursts.
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(
                slimFaasOptions.Value.StatusStream.StateIntervalMilliseconds));
            int activityBatchSize = Math.Max(1, slimFaasOptions.Value.StatusStream.LiveActivityBatchSize);
            var activityAvailableTask = reader.WaitToReadAsync(ct).AsTask();
            var stateTickTask = timer.WaitForNextTickAsync(ct).AsTask();

            while (!ct.IsCancellationRequested)
            {
                var completedTask = await Task.WhenAny(activityAvailableTask, stateTickTask);

                if (completedTask == activityAvailableTask)
                {
                    if (!await activityAvailableTask)
                    {
                        break;
                    }

                    await WritePendingActivityAsync(context, reader, activityBatchSize, ct, includeDeadLetters);

                    if (stateTickTask.IsCompleted)
                    {
                        if (!await stateTickTask)
                        {
                            break;
                        }

                        await context.Response.WriteAsync(await SlimFaas.Streams.StreamObservation.ProjectAsync(context,
                            await snapshotCache.GetStateFrameAsync(false, includeDeadLetters, ct), ct), ct);
                        stateTickTask = timer.WaitForNextTickAsync(ct).AsTask();
                    }

                    await context.Response.Body.FlushAsync(ct);
                    activityAvailableTask = reader.WaitToReadAsync(ct).AsTask();
                    continue;
                }

                if (!await stateTickTask)
                {
                    break;
                }

                // Send full state periodically
                await context.Response.WriteAsync(await SlimFaas.Streams.StreamObservation.ProjectAsync(context,
                    await snapshotCache.GetStateFrameAsync(false, includeDeadLetters, ct), ct), ct);
                await context.Response.Body.FlushAsync(ct);
                stateTickTask = timer.WaitForNextTickAsync(ct).AsTask();
            }
        }
        catch (OperationCanceledException ex)
        {
            logger.LogStatusStreamClientDisconnected(ex);
        }
        finally
        {
            if (includeActivity) tracker.Unsubscribe(channel);
            else { channel.Writer.TryComplete(); tracker.ReleaseStreamClient(); }
        }
    }

    private static async Task WritePendingActivityAsync(
        HttpContext context,
        ChannelReader<NetworkActivityEvent> reader,
        int activityBatchSize,
        CancellationToken ct,
        bool includeDeadLetters = false)
    {
        int maxEventsPerWake = activityBatchSize * 10;
        int writtenEvents = 0;

        while (writtenEvents < maxEventsPerWake && reader.TryRead(out var firstEvent))
        {
            if ((!includeDeadLetters && firstEvent.Type.StartsWith("dead_letter", StringComparison.Ordinal)) ||
                !SlimFaas.Streams.StreamObservation.Visible(context, firstEvent) || !DataObservation.Visible(context, firstEvent))
            {
                writtenEvents++;
                continue;
            }
            var batch = new List<NetworkActivityEvent>(activityBatchSize) { StatusStreamPrivacy.ForBrowser(firstEvent) };
            while (batch.Count < activityBatchSize
                   && writtenEvents + batch.Count < maxEventsPerWake
                   && reader.TryRead(out var nextEvent))
            {
                if ((!includeDeadLetters && nextEvent.Type.StartsWith("dead_letter", StringComparison.Ordinal)) ||
                    !SlimFaas.Streams.StreamObservation.Visible(context, nextEvent) || !DataObservation.Visible(context, nextEvent))
                {
                    writtenEvents++;
                    continue;
                }
                batch.Add(StatusStreamPrivacy.ForBrowser(nextEvent));
            }

            writtenEvents += batch.Count;

            if (batch.Count == 1)
            {
                string json = JsonSerializer.Serialize(batch[0], StatusStreamSerializerContext.Default.NetworkActivityEvent);
                await context.Response.WriteAsync($"event: activity\ndata: {json}\n\n", ct);
                continue;
            }

            string batchJson = JsonSerializer.Serialize(batch, StatusStreamSerializerContext.Default.ListNetworkActivityEvent);
            await context.Response.WriteAsync($"event: activity_batch\ndata: {batchJson}\n\n", ct);
        }
    }
}
