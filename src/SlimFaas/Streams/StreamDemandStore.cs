using System.Collections.Immutable;
using SlimData;
using SlimData.Commands;
using SlimFaas.Kubernetes;

namespace SlimFaas.Streams;

public sealed class StreamDemandStore
{
    internal SlimDataQueueSignal Changed { get; } = new();
    private Func<SlimDataPayload>? _read;
    internal void SetReader(Func<SlimDataPayload> reader) => Volatile.Write(ref _read, reader);
    internal IReadOnlyDictionary<string, long> Capture()
    {
        var reader = Volatile.Read(ref _read);
        if (reader is null) return ImmutableDictionary<string, long>.Empty;
        var payload = reader();
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        // Count physical leases once, including callbacks that outlive a BroadcastAny ACK.
        var leases = new Dictionary<(string Stream, string Function), long>();
        foreach (var attempt in DurableStreamStore.ActiveAttempts(payload))
        {
            var key = (attempt.Stream, attempt.Function);
            leases[key] = leases.GetValueOrDefault(key) + 1;
        }
        foreach (var definition in DurableStreamStore.Definitions(payload))
            foreach (var subscription in DurableStreamStore.Subscriptions(payload, definition.Name))
            {
                long work = subscription.Active ? DurableStreamStore.Counters(payload, definition, subscription).RunnableCount : 0;
                work = Math.Max(work, leases.GetValueOrDefault((definition.Name, subscription.Function)));
                if (subscription.Active || work > 0)
                    result[subscription.Function] = result.GetValueOrDefault(subscription.Function) + work;
            }
        return result;
    }
}

internal static class StreamScaling
{
    internal static (DeploymentInformation Function, ScalerEvaluation? Evaluation) Include(
        DeploymentInformation function, ScalerEvaluation? evaluation, IReadOnlyDictionary<string, long>? demand)
    {
        if (demand is null || !demand.TryGetValue(function.Deployment, out long work))
            return (function, evaluation);
        var config = function.Scale ?? new ScaleConfig();
        // Work is already summed across the function's subscriptions. The threshold is per replica.
        var trigger = new ScaleTrigger(ScaleMetricType.AverageValue, "stream_work", "", function.NumberParallelRequestPerPod);
        var augmented = config with { Triggers = config.Triggers.Append(trigger).ToArray() };
        return (function with { Scale = augmented }, new ScalerEvaluation((evaluation?.Triggers ?? [])
            .Append(new ScalerTriggerResult(trigger, new ScalerResult(ScalerState.Valid, work, work > 0), config.Triggers.Count)).ToArray()));
    }
}
