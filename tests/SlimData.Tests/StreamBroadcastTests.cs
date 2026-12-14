using System.Collections.Immutable;
using MemoryPack;
using SlimData.Commands;

namespace SlimData.Tests;

public sealed class StreamBroadcastTests
{
    private readonly SlimDataState _state = new(
        ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
        ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
        ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
    private long _now = DateTime.UtcNow.Ticks;
    private SlimDataPayload Payload => _state.CapturePayload();
    private DurableStreamSubscription Subscription => DurableStreamStore.Subscription(Payload, "orders", "worker")!;
    private DurableStreamCounters Counts => DurableStreamStore.Counters(Payload, DurableStreamStore.Definition(Payload, "orders")!, Subscription);
    private DurableStreamMutationResult Apply(DurableStreamAction action, string? target = null, string[]? ids = null,
        string element = "", int code = 200, string message = "", StreamDeliveryMode mode = StreamDeliveryMode.Single,
        int maximum = 3, int length = 50)
    {
        var command = new DurableStreamMutation
        {
            Action = action, Function = "worker", Stream = "orders", NowTicks = _now, TargetId = target,
            TargetIds = ids, ElementId = element, MessageId = message, NewId = Guid.NewGuid().ToString("N"),
            Owner = "leader", Replica = target ?? "api", StatusCode = code, MaximumParallel = maximum,
            MaximumPerReplica = 1, Retries = [1], RetryStatuses = [503], TimeoutSeconds = 5,
            MaxLength = length, DeliveryMode = mode, Value = [42]
        };
        return DurableStreamStore.Apply(MemoryPackPayload.Deserialize<DurableStreamMutation>(
            MemoryPackPayload.Serialize(command))!, _state);
    }

    [Fact]
    public void Stored_subscription_without_broadcast_fields_defaults_to_single()
    {
        // Old MemoryPack objects end after the eleven original fields, before the enum and array.
        byte[] bytes = MemoryPackSerializer.Serialize(new DurableStreamSubscription { Function = "worker", NextSequence = 42 });
        bytes[0] = 11;
        var legacy = MemoryPackSerializer.Deserialize<DurableStreamSubscription>(bytes.AsSpan(0, bytes.Length - 8))!;
        Assert.Equal("worker", legacy.Function);
        Assert.Equal(42, legacy.NextSequence);
        Assert.Equal(StreamDeliveryMode.Single, legacy.DeliveryMode);
        Assert.Null(legacy.PreviousModes);
    }

    private string Start(StreamDeliveryMode mode, int length = 50)
    {
        Apply(DurableStreamAction.Configure, length: length);
        Apply(DurableStreamAction.Subscribe, mode: mode);
        return Apply(DurableStreamAction.Append).MessageId!;
    }

    private DurableStreamDelivery Reserve(string target, params string[] all) =>
        Assert.IsType<DurableStreamDelivery>(Apply(DurableStreamAction.Reserve, target, all).Delivery);

    private DurableStreamMutationResult Complete(DurableStreamDelivery attempt, int code = 200) =>
        Apply(DurableStreamAction.Complete, element: attempt.ElementId, code: code);

    [Fact]
    public void Any_commits_once_but_keeps_both_running_and_deferred_reservations()
    {
        string id = Start(StreamDeliveryMode.BroadcastAny);
        var a = Reserve("a", "a", "b", "c", "d");
        var b = Reserve("b");
        var c = Reserve("c");
        Assert.NotEqual(a.ElementId, b.ElementId);
        Assert.Equal(id, c.MessageId);
        Complete(b, 202);
        Complete(c, 202);
        Assert.Equal(1, Counts.WaitingForCallbackCount);
        Assert.Equal("Acknowledged", Complete(a, 204).Outcome);
        Assert.Equal(0, Counts.Lag);
        Assert.Equal(2, DurableStreamStore.Running(Payload, "worker"));
        Assert.Null(Apply(DurableStreamAction.Reserve, "d", ["d"]).Delivery);
        Assert.Equal(409, Apply(DurableStreamAction.Delete).Status);
        Assert.True(Complete(a).Unchanged);
        Assert.True(Complete(b, 500).Unchanged);
        Assert.Equal(204, Subscription.LastStatus);
        Assert.Equal(1, DurableStreamStore.Running(Payload, "worker"));
        _now += 6 * TimeSpan.TicksPerSecond;
        Apply(DurableStreamAction.Sweep);
        Assert.Equal(0, DurableStreamStore.Running(Payload, "worker"));
        Assert.Equal(409, Complete(c).Status);
        Assert.Equal(0, Counts.Lag);
    }

    [Theory]
    [InlineData(404, true)]
    [InlineData(503, true)]
    [InlineData(400, false)]
    public void Any_retries_only_the_agreed_status_combinations_and_rediscovers(int code, bool retry)
    {
        string id = Start(StreamDeliveryMode.BroadcastAny);
        var a = Reserve("a", "a", "b");
        var b = Reserve("b");
        Complete(a, 404);
        Complete(b, 202);
        Assert.Null(Apply(DurableStreamAction.Reserve, "new", ["new"]).Delivery);
        Complete(b, code);
        Assert.Equal(retry ? 1 : 0, Counts.RetryScheduledCount);
        _now += TimeSpan.TicksPerSecond;
        if (retry)
        {
            var next = Reserve("new", "new");
            Assert.Equal(2, next.Attempt);
            Assert.Equal(id, next.MessageId);
            Assert.Equal(404, Complete(b).Status);
            Complete(next);
            Assert.Equal(0, Counts.Lag);
        }
        else Assert.Equal(1, Counts.FailedCount);
    }

    [Fact]
    public void All_keeps_successes_retries_one_replica_and_ignores_newcomers()
    {
        string id = Start(StreamDeliveryMode.BroadcastAll);
        var a = Reserve("a", "a", "b", "c");
        var b = Reserve("b");
        Complete(a);
        Complete(b, 503);
        var c = Reserve("c");
        Complete(c, 202);
        Assert.Equal(1, Counts.PendingCount);
        Assert.Equal(1, Counts.RetryScheduledCount);
        Assert.Equal(1, Counts.WaitingForCallbackCount);
        _now += TimeSpan.TicksPerSecond;
        Assert.Null(Apply(DurableStreamAction.Reserve, "a", ["a", "b", "c"]).Delivery);
        Assert.Null(Apply(DurableStreamAction.Reserve, "new", ["new"]).Delivery);
        var again = Reserve("b");
        Assert.Equal(2, again.Attempt);
        Assert.NotEqual(b.ElementId, again.ElementId);
        Assert.Equal(404, Complete(b).Status);
        Complete(again);
        Assert.Equal(1, Counts.Lag);
        Apply(DurableStreamAction.Retire, ids: ["c"], message: id);
        Assert.Equal(0, Counts.Lag);
        Assert.Equal(409, Complete(c).Status);
        Assert.Equal(0, DurableStreamStore.Running(Payload, "worker"));
        Assert.Equal(1, Subscription.AcknowledgedThrough);
    }

    [Fact]
    public void All_without_success_restarts_on_replacement_and_exhausts_its_budget()
    {
        string id = Start(StreamDeliveryMode.BroadcastAll);
        Reserve("a", "a", "b");
        Apply(DurableStreamAction.Retire, ids: ["a", "b"], message: id);
        Assert.Equal(1, Counts.RetryScheduledCount);
        _now += TimeSpan.TicksPerSecond;
        var replacement = Reserve("c", "c");
        Assert.Equal(2, replacement.Attempt);
        Apply(DurableStreamAction.Retire, ids: ["c"], message: id);
        Assert.Equal(1, Counts.FailedCount);
        Assert.Equal(0, Counts.RunnableCount);
        Assert.Equal(0, Subscription.AcknowledgedThrough);
    }

    [Fact]
    public void Losing_the_last_target_after_its_retry_does_not_reset_the_budget()
    {
        string id = Start(StreamDeliveryMode.BroadcastAll);
        Complete(Reserve("a", "a"), 503);
        _now += TimeSpan.TicksPerSecond;
        var retry = Reserve("a");
        Assert.Equal(2, retry.Attempt);
        Apply(DurableStreamAction.Retire, ids: ["a"], message: id);
        Assert.Equal(1, Counts.FailedCount);
        Assert.Equal(0, Counts.RetryScheduledCount);
        Assert.Equal(0, Subscription.AcknowledgedThrough);
    }

    [Fact]
    public void Callback_cannot_acknowledge_past_max_age_between_sweeps()
    {
        Apply(DurableStreamAction.Configure);
        Apply(DurableStreamAction.Subscribe, mode: StreamDeliveryMode.BroadcastAll);
        Apply(DurableStreamAction.Append);
        _now += 86399 * TimeSpan.TicksPerSecond;
        var a = Reserve("a", "a");
        Complete(a, 202);
        _now += TimeSpan.TicksPerSecond;
        Assert.Equal(410, Complete(a).Status);
        Assert.Equal(1, Subscription.RetentionGapCount);
        Assert.Equal(0, Subscription.AcknowledgedThrough);
        Assert.Equal(0, DurableStreamStore.Running(Payload, "worker"));
    }

    [Fact]
    public void Mode_boundaries_apply_at_append_even_before_first_reservation()
    {
        string first = Start(StreamDeliveryMode.Single);
        Apply(DurableStreamAction.Subscribe, mode: StreamDeliveryMode.BroadcastAll);
        string second = Apply(DurableStreamAction.Append).MessageId!;
        Apply(DurableStreamAction.Subscribe, mode: StreamDeliveryMode.BroadcastAny);
        Apply(DurableStreamAction.Append);
        var single = Reserve("a");
        Assert.Equal(first, single.MessageId);
        Assert.Equal(StreamDeliveryMode.Single, single.DeliveryMode);
        Complete(single);
        Assert.Equal(409, Apply(DurableStreamAction.Reserve).Status);
        var all = Reserve("b", "b");
        Assert.Equal(second, all.MessageId);
        Assert.Equal(StreamDeliveryMode.BroadcastAll, all.DeliveryMode);
        Complete(all);
        Assert.Equal(StreamDeliveryMode.BroadcastAny, Reserve("c", "c").DeliveryMode);
        Assert.Null(Subscription.PreviousModes);
    }

    [Theory]
    [InlineData(StreamDeliveryMode.BroadcastAny)]
    [InlineData(StreamDeliveryMode.BroadcastAll)]
    public void Retention_removes_one_logical_message_and_preserves_live_leases(StreamDeliveryMode mode)
    {
        string id = Start(mode, 1);
        var a = Reserve("a", "a", "b");
        var b = Reserve("b");
        Complete(a, 202);
        Apply(DurableStreamAction.Append);
        Assert.Null(DurableStreamStore.Delivery(Payload, "orders", "worker", id));
        Assert.Equal(1, Subscription.RetentionGapCount);
        Assert.Equal(410, Complete(a).Status);
        Assert.Equal(1, DurableStreamStore.Running(Payload, "worker"));
        _now += 6 * TimeSpan.TicksPerSecond;
        Apply(DurableStreamAction.Sweep);
        Assert.Null(DurableStreamStore.Attempt(Payload, b.ElementId));
        Assert.Equal(0, DurableStreamStore.Running(Payload, "worker"));
    }
}
