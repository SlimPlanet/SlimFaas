using MemoryPack;
using SlimData.Commands;

namespace SlimData;

public enum StreamDeliveryMode
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1720", Justification = "Single is the public subscription mode name.")]
    Single,
    BroadcastAny,
    BroadcastAll
}

[MemoryPackable]
public sealed partial record StreamModeRange(long Through, StreamDeliveryMode Mode);

[MemoryPackable]
public sealed partial class StreamTarget
{
    public string Id { get; set; } = "";
    public string ElementId { get; set; } = "";
    public string State { get; set; } = "Pending";
    public int Attempt { get; set; }
    public int LastStatus { get; set; }
    public long RetryAtTicks { get; set; }
}

public static partial class DurableStreamStore
{
    internal static IEnumerable<DurableStreamDelivery> ActiveAttempts(SlimDataPayload payload) =>
        Hash(payload, ActiveAttemptKey).Values.Select(Decode<DurableStreamDelivery>).OfType<DurableStreamDelivery>();

    public static IEnumerable<DurableStreamDelivery> ActiveAttempts(SlimDataPayload payload, string stream) =>
        ActiveAttempts(payload).Where(item => item.Stream == stream);

    public static DurableStreamDelivery? Delivery(SlimDataPayload payload, string stream, string function, string id) =>
        Decode<DurableStreamDelivery>(Hash(payload, DeliveriesKey(stream, function)).GetValueOrDefault(id));

    // Only undispatched messages need mode boundaries. Once reserved the delivery owns its mode.
    private static void ChangeMode(DurableStreamSubscription subscription, StreamDeliveryMode mode,
        DurableStreamDefinition definition)
    {
        if (subscription.DeliveryMode == mode) return;
        long next = Math.Max(subscription.NextSequence, definition.Earliest);
        var ranges = (subscription.PreviousModes ?? []).Where(r => r.Through >= next).ToList();
        if (next <= definition.Tail && (ranges.Count == 0 || ranges[^1].Through < definition.Tail))
            ranges.Add(new(definition.Tail, subscription.DeliveryMode));
        subscription.PreviousModes = ranges.Count == 0 ? null : ranges.ToArray();
        subscription.DeliveryMode = mode;
    }

    private static void ForgetAttempts(SlimDataState state, DurableStreamDelivery delivery)
    {
        if (delivery.Targets is null)
            Remove(state, AttemptKey, delivery.ElementId);
        else
            foreach (var target in delivery.Targets)
                if (target.ElementId.Length > 0 && !Hash(state.CapturePayload(), ActiveAttemptKey).ContainsKey(target.ElementId))
                    Remove(state, AttemptKey, target.ElementId);
    }

    private static void Acknowledge(SlimDataState state, DurableStreamDefinition definition,
        DurableStreamSubscription subscription, string messageId)
    {
        string key = AcksKey(definition.Name, subscription.Generation);
        Put(state, key, messageId, [1]);
        var payload = state.CapturePayload();
        var message = Message(payload, definition.Name, messageId)!;
        subscription.LastAcknowledged = Math.Max(subscription.LastAcknowledged, message.Sequence);
        var acks = Hash(payload, key);
        while (subscription.AcknowledgedThrough < definition.Tail &&
               acks.ContainsKey(Id(definition, subscription.AcknowledgedThrough + 1)))
            subscription.AcknowledgedThrough++;
    }

    private static bool Due(StreamTarget target, long now) =>
        target.State == "Pending" || target.State == "RetryScheduled" && target.RetryAtTicks <= now;

    internal static bool HasWork(DurableStreamDelivery delivery, string? target, long now) =>
        delivery.State == "RetryScheduled" ? delivery.RetryAtTicks <= now :
        delivery.State == "Distributing" && delivery.Targets!.Any(t => t.Id == target && Due(t, now));

    internal static bool CanReserve(SlimDataPayload payload, string function, string replica, int maximum, int perReplica, long now)
    {
        var running = ReservationRunning(payload, function, replica, now);
        if (HttpAdmissionStore.Read(payload, function) is { } budget)
        {
            if (budget.Maximum > 0)
            {
                var policy = budget.Pods.FirstOrDefault(p => p.Target == replica);
                if (policy is not { Async: true }) return false;
                maximum = Math.Min(maximum, budget.Maximum);
                perReplica = Math.Min(perReplica, policy.Capacity);
            }
            running.Total += budget.Slots.Count(slot => slot.CountsAt(now));
            running.Replica += budget.Slots.Count(slot => slot.CountsAt(now) && slot.Target == replica);
        }
        return running.Total < maximum && running.Replica < perReplica;
    }

    private static DurableStreamMutationResult Reserve(SlimDataState state, DurableStreamDefinition definition,
        DurableStreamSubscription subscription, DurableStreamMutation mutation)
    {
        var payload = state.CapturePayload();
        if (!CanReserve(payload, mutation.Function, mutation.Replica, mutation.MaximumParallel, mutation.MaximumPerReplica, mutation.NowTicks))
            return new() { Status = 204 };
        var due = Deliveries(payload, mutation.Stream, mutation.Function)
            .Where(item => HasWork(item, mutation.TargetId, mutation.NowTicks))
            .MinBy(item => item.MessageId, StringComparer.Ordinal);
        long next = Math.Max(definition.Earliest, subscription.NextSequence);
        if (due is null && next > definition.Tail) return new() { Status = 204 };
        var mode = due?.DeliveryMode ?? subscription.PreviousModes?.FirstOrDefault(r => r.Through >= next)?.Mode ??
            subscription.DeliveryMode;
        if (mode != StreamDeliveryMode.Single && mutation.TargetId is null)
            return Error(409, "Broadcast subscriptions require push delivery.");
        string id = due?.MessageId ?? Id(definition, next);
        if (Attempt(payload, mutation.NewId) is not null) return Error(409, "Duplicate attempt.");
        // Preserve the existing Single behavior of reading the current policy on each retry.
        var policy = mode == StreamDeliveryMode.Single ? null : due;
        var delivery = new DurableStreamDelivery
        {
            Stream = mutation.Stream, Function = mutation.Function, MessageId = id,
            SubscriptionGeneration = subscription.Generation, ElementId = mutation.NewId,
            Owner = mutation.Owner, Replica = mutation.Replica, Attempt = (due?.Attempt ?? 0) + 1,
            TimeoutSeconds = policy?.TimeoutSeconds ?? mutation.TimeoutSeconds,
            Retries = policy?.Retries ?? mutation.Retries, RetryStatuses = policy?.RetryStatuses ?? mutation.RetryStatuses,
            DeliveryMode = mode
        };
        delivery.DeadlineTicks = Deadline(mutation.NowTicks, delivery.TimeoutSeconds);
        int targetCount = 1;
        if (mode == StreamDeliveryMode.Single)
        {
            if (due is not null) ForgetAttempts(state, due);
            SaveDelivery(state, delivery);
        }
        else
        {
            var logical = due;
            if (logical is null || logical.State == "RetryScheduled")
            {
                var candidates = mutation.WebSocket ? ConnectedTargets(payload, mutation) : mutation.TargetIds;
                if (candidates is not { Length: > 0 } ready || !ready.Contains(mutation.TargetId!, StringComparer.Ordinal))
                    return new() { Status = 204 };
                if (due is not null) ForgetAttempts(state, due);
                logical = new()
                {
                    Stream = mutation.Stream, Function = mutation.Function, MessageId = id,
                    SubscriptionGeneration = subscription.Generation, DeliveryMode = mode, State = "Distributing",
                    TimeoutSeconds = delivery.TimeoutSeconds, Retries = delivery.Retries, RetryStatuses = delivery.RetryStatuses,
                    StartedTicks = mutation.NowTicks, Attempt = delivery.Attempt, Targets = ready.Select(name => new StreamTarget { Id = name }).ToArray()
                };
            }
            var target = logical.Targets!.First(t => t.Id == mutation.TargetId);
            if (target.ElementId.Length > 0) Remove(state, AttemptKey, target.ElementId);
            target.Attempt = target.Attempt == 0 ? logical.Attempt : target.Attempt + 1;
            target.State = "Running";
            target.ElementId = delivery.ElementId;
            target.RetryAtTicks = 0;
            delivery.TargetId = target.Id;
            delivery.Attempt = target.Attempt;
            targetCount = logical.Targets!.Length;
            SaveAttempt(state, delivery, MemoryPackPayload.Serialize(delivery));
            SaveDelivery(state, logical);
        }
        HttpAdmissionStore.ReclaimIdle(state, mutation.Function);
        if (due is null)
        {
            subscription.NextSequence = next + 1;
            if (subscription.PreviousModes is { Length: > 0 } ranges && ranges[0].Through <= next)
                subscription.PreviousModes = ranges[^1].Through <= next ? null : ranges.Where(r => r.Through > next).ToArray();
            Put(state, SubscriptionsKey(mutation.Stream), subscription.Function, MemoryPackPayload.Serialize(subscription));
        }
        Save(state, definition);
        return new() { Delivery = delivery, MessageId = id, DeliveryMode = mode, TargetCount = targetCount };
    }

    private static DurableStreamMutationResult CompleteTarget(SlimDataState state, DurableStreamDefinition definition,
        DurableStreamSubscription subscription, DurableStreamDelivery attempt, int status, long now)
    {
        if (attempt.State is not ("Running" or "WaitingForCallback"))
            return attempt.State == "Acknowledged" ? new() { Unchanged = true } : Error(409, "Inactive attempt.");
        var payload = state.CapturePayload();
        var logical = Delivery(payload, attempt.Stream, attempt.Function, attempt.MessageId);
        var target = logical?.Targets?.FirstOrDefault(t => t.ElementId == attempt.ElementId);
        bool expired = attempt.DeadlineTicks <= now;
        if (expired) status = 504;
        if (status == 202 && attempt.State == "WaitingForCallback") return new() { Unchanged = true };
        attempt.LastStatus = status;
        attempt.State = status switch
        {
            202 => "WaitingForCallback",
            >= 200 and < 300 => "Acknowledged",
            _ => "Failed"
        };
        // A winning sibling closes the logical delivery only. The physical lease still belongs to this attempt.
        SaveAttempt(state, attempt, MemoryPackPayload.Serialize(attempt));
        if (target is null || logical is null)
        {
            if (status != 202) Remove(state, AttemptKey, attempt.ElementId);
            return Error(410, "Delivery left retention.");
        }
        if (target.State == "Removed") return Error(409, "Replica retired.");
        target.State = attempt.State;
        target.LastStatus = status;
        if (logical.State is "Acknowledged" or "Failed")
        {
            SaveDelivery(state, logical);
            Save(state, definition);
            return new() { Unchanged = true };
        }
        if (logical.DeliveryMode == StreamDeliveryMode.BroadcastAll && target.State == "Failed" &&
            Retryable(logical, status) && target.Attempt <= logical.Retries.Length)
        {
            target.State = "RetryScheduled";
            target.RetryAtTicks = Deadline(now, logical.Retries[target.Attempt - 1]);
        }
        logical.LastStatus = status;
        var result = Resolve(state, definition, subscription, logical, now);
        if (expired)
        {
            result.Status = 409;
            result.Error = "Delivery lease expired.";
        }
        return result;
    }

    private static bool Retryable(DurableStreamDelivery delivery, int status) =>
        status == 504 || delivery.RetryStatuses.Contains(status);

    private static DurableStreamMutationResult Resolve(SlimDataState state, DurableStreamDefinition definition,
        DurableStreamSubscription subscription, DurableStreamDelivery logical, long now)
    {
        var targets = logical.Targets!;
        bool any = logical.DeliveryMode == StreamDeliveryMode.BroadcastAny;
        int successes = targets.Count(t => t.State == "Acknowledged");
        int removed = targets.Count(t => t.State == "Removed");
        if (successes > 0 && (any || successes + removed == targets.Length))
        {
            logical.State = "Acknowledged";
            logical.LastStatus = targets.First(t => t.State == "Acknowledged").LastStatus;
            foreach (var target in targets)
                if (target.State == "Pending") target.State = "Skipped";
            Acknowledge(state, definition, subscription, logical.MessageId);
        }
        else if (targets.All(t => t.State is "Failed" or "Removed" or "Acknowledged"))
        {
            // A replacement round must also pay for retries already spent on an individual target.
            if (removed == targets.Length) logical.Attempt = targets.Max(t => t.Attempt);
            bool retry = removed == targets.Length || any &&
                (targets.All(t => t.State == "Removed" || t.LastStatus == 404) ||
                 targets.Any(t => t.State != "Removed" && Retryable(logical, t.LastStatus)));
            if (retry && logical.Attempt <= logical.Retries.Length)
            {
                logical.State = "RetryScheduled";
                logical.RetryAtTicks = Deadline(now, logical.Retries[logical.Attempt - 1]);
            }
            else
                logical.State = "Failed";
        }
        subscription.LastStatus = logical.LastStatus;
        Put(state, SubscriptionsKey(logical.Stream), subscription.Function, MemoryPackPayload.Serialize(subscription));
        SaveDelivery(state, logical);
        Save(state, definition);
        return new()
        {
            MessageId = logical.MessageId, Outcome = logical.State, DeliveryMode = logical.DeliveryMode,
            TargetCount = targets.Length
        };
    }

    private static string[] ConnectedTargets(SlimDataPayload payload, DurableStreamMutation mutation) =>
        WebSocketDirectoryStore.Connections(payload, mutation.NowTicks)
            .Where(item => item.Function == mutation.Function).Select(item => item.Id).Order(StringComparer.Ordinal).ToArray();

    private static DurableStreamMutationResult Retire(SlimDataState state, DurableStreamDefinition definition,
        DurableStreamMutation mutation)
    {
        var payload = state.CapturePayload();
        var subscription = Subscription(payload, mutation.Stream, mutation.Function);
        var logical = Delivery(payload, mutation.Stream, mutation.Function, mutation.MessageId);
        if (subscription?.Active != true || logical?.State != "Distributing" ||
            logical.SubscriptionGeneration != subscription.Generation || mutation.TargetIds is null)
            return new() { Unchanged = true };
        var connected = mutation.WebSocket ? ConnectedTargets(payload, mutation) : [];
        int removed = 0;
        foreach (var target in logical.Targets!)
        {
            if (target.State is "Acknowledged" or "Removed" || connected.Contains(target.Id, StringComparer.Ordinal) || !mutation.TargetIds.Contains(target.Id, StringComparer.Ordinal))
                continue;
            if (logical.DeliveryMode == StreamDeliveryMode.BroadcastAny && target.State != "Pending") continue;
            target.State = "Removed";
            removed++;
        }
        if (removed == 0) return new() { Unchanged = true };
        var result = Resolve(state, definition, subscription, logical, mutation.NowTicks);
        result.RemovedCount = removed;
        return result;
    }
}
