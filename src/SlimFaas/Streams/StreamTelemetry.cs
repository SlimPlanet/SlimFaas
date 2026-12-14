using System.Diagnostics;
using System.Diagnostics.Metrics;
using SlimData;

namespace SlimFaas.Streams;

internal static class StreamTelemetry
{
    internal const string Name = "SlimFaas.Streams";
    internal static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly Counter<long> Events = Meter.CreateCounter<long>("slimfaas.stream.events");
    private static readonly Counter<long> Removed = Meter.CreateCounter<long>("slimfaas.stream.targets.removed");
    private static readonly Histogram<long> Targets = Meter.CreateHistogram<long>("slimfaas.stream.targets");

    internal static void Record(Activity? span, DurableStreamMutation mutation, DurableStreamMutationResult result,
        DurableStreamDelivery? attempt, string type)
    {
        string mode = mutation.Action is DurableStreamAction.Append or DurableStreamAction.Delete
            ? "none" : result.DeliveryMode.ToString();
        span?.SetTag("messaging.destination.name", mutation.Stream);
        span?.SetTag("messaging.message.id", result.MessageId ?? attempt?.MessageId);
        span?.SetTag("slimfaas.stream.mode", mode);
        span?.SetTag("slimfaas.stream.event", type);
        span?.SetTag("slimfaas.stream.outcome", result.Outcome);
        span?.SetTag("slimfaas.stream.targets", result.TargetCount);
        span?.SetTag("slimfaas.stream.removed", result.RemovedCount);
        span?.SetTag("slimfaas.stream.attempt", attempt?.Attempt);
        span?.SetTag("slimfaas.stream.replica", attempt?.TargetId);
        var tags = new TagList { { "mode", mode }, { "event", type } };
        Events.Add(1, tags);
        if (result.RemovedCount > 0) Removed.Add(result.RemovedCount, tags);
        if (result.Delivery is { } reserved)
        {
            Targets.Record(result.TargetCount, tags);
            if (reserved.Attempt > 1)
                Events.Add(1, new TagList { { "mode", mode }, { "event", "stream_redelivery" } });
        }
    }
}
