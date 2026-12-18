using System.Collections.Immutable;
using SlimData.Commands;

namespace SlimData.Tests;

public sealed class HttpAdmissionTests
{
    private const long Now = 639000000000000000;
    private static readonly HttpAdmissionMutation Policy = new()
    {
        Action = HttpAdmissionAction.Configure, Function = "worker", Term = 1, Revision = 1,
        Maximum = 10, Pods = [new("10.0.0.1", "pod1", 7, true, true)]
    };

    private static SlimDataState Create() => new(
        ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
        ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
        ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);

    private static SlimDataBatchOperationResult Apply(SlimDataState state, HttpAdmissionMutation m, long now = Now)
    {
        var command = MemoryPackPayload.Deserialize<HttpAdmissionMutation>(MemoryPackPayload.Serialize(m))!;
        HttpAdmissionStore.Validate(command);
        var result = new SlimDataBatchOperationResult();
        HttpAdmissionStore.Apply(command, state, now, result);
        return result;
    }

    [Theory]
    [InlineData(1, 2, false)]
    [InlineData(2, 1, false)]
    [InlineData(0, 1, true)]
    public void Delayed_stream_obeys_the_current_limits(int maximum, int capacity, bool allowed)
    {
        var state = Create();
        Apply(state, Policy with { Maximum = 2, Pods = [new("10.0.0.1", "pod1", 2, true, true)] });
        Assert.True(Apply(state, Claim(0)).Applied);
        bool CanReserve() => DurableStreamStore.CanReserve(state.CapturePayload(), "worker", "10.0.0.1", 2, 2, Now);
        Assert.True(CanReserve());
        Assert.True(Apply(state, Policy with
        {
            Revision = 2, Maximum = maximum, Pods = [new("10.0.0.1", "pod1", capacity, true, true)]
        }).Applied);
        Assert.Equal(allowed, CanReserve());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Earlier_stream_reservation_cannot_skip_a_later_uncertain_exchange(bool perPod)
    {
        var state = Create();
        Apply(state, Policy with { Maximum = 2, Pods = [new("10.0.0.1", "pod1", 2, true, true)] });
        await EnqueueAsync(state);
        var pop = Claim(0) with { Action = HttpAdmissionAction.Dequeue };
        Assert.True(Apply(state, pop).Applied);
        Assert.True(Apply(state, new()
        {
            Action = HttpAdmissionAction.Response, Id = "job", Function = "worker",
            Status = 500, Source = "Transport",
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 0, pop.Id))
        }, Now + 1).Applied);
        Assert.True(Apply(state, Claim(1), Now + 2).Applied);
        var payload = state.CapturePayload();
        Assert.False(DurableStreamStore.CanReserve(payload, "worker", "10.0.0.1", perPod ? 10 : 2, perPod ? 2 : 10, Now));
        Assert.False(Apply(state, Claim(2), Now).Applied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_success_after_timeout_and_a_retry_of_the_callback_are_idempotent(bool managed)
    {
        var state = Create();
        if (managed)
            DeadLetterStateMachine.Apply(new()
            {
                Action = DeadLetterAction.Policy, Function = "worker", NowTicks = Now,
                Policy = new() { Enabled = true, MaxLength = 100, MaxAgeSeconds = 600 }
            }, state);
        await EnqueueAsync(state);
        await SlimDataInterpreter.DoListRightPopAsync(new()
        {
            Key = "Queue:worker", NowTicks = Now, Count = 1, IdTransaction = "ordinary", ReservedIps = []
        }, state);
        var callback = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.Callback, Source = "LegacyCallback", Id = "job", Function = "worker", Status = 200
        };
        long late = Now + 11 * TimeSpan.TicksPerSecond;
        Assert.True(Apply(state, callback, late).Applied);
        Assert.Empty(state.Queues["Queue:worker"]);
        Assert.True(Apply(state, callback, late + 1).Applied);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2000)]
    public void Filtered_capacity_skips_quarantined_deadlines_on_success_and_refusal(int count)
    {
        var state = Create();
        var queue = IndexedQueue.Empty;
        var budget = new HttpBudget();
        const long start = Now - TimeSpan.TicksPerSecond;
        for (int i = 0; i < count; i++)
        {
            var item = new QueueElement(default, $"old-{i}", start, 1, [], [new(start, "old", reservedIp: "pod")], []);
            queue = queue.Set(item).Protect(item.Id);
            budget.SetContract(item.Id, "filtered:" + HttpAdmissionStore.Proof("worker", item));
        }
        int visits = 0;
        queue = queue.Set(new QueueElement(default, "first", Now, 3, [], [], []))
            .Set(new QueueElement(default, "second", Now, 1, [], [], [])).ObserveExpiryVisits(() => visits++);
        Assert.Equal(count, queue.Expired(Now).Count());
        Assert.Equal(count, visits);
        visits = 0;
        state.SetQueue("Queue:worker", queue);
        HttpAdmissionStore.Save(state, "worker", budget);
        var proposal = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.DequeueFiltered, Function = "worker", Term = 1, Maximum = 2,
            Pods = [new("pod", "uid", 1, false, true)]
        };
        for (int i = 0; i < 32; i++)
            Assert.Equal(i == 0, Apply(state, proposal with { Id = $"pop-{i}" }).Applied);
        Assert.True(Apply(state, proposal with { Id = "other", Pods = [new("other", "B", 1, false, true)] }).Applied);
        queue = state.Queue("Queue:worker");
        Assert.Equal(2, queue.Running(Now));
        Assert.Equal(1, queue.Running(Now, "pod"));
        Assert.Equal(0, queue.Running(Now + TimeSpan.TicksPerSecond, "other"));
        Assert.Equal(1, queue.Running(Now + TimeSpan.TicksPerSecond));
        Assert.Equal(count + 1, queue.Running(Now - 1, "pod"));
        Assert.Equal(count + 2, queue.Running(Now - 1));
        Assert.Equal(["first", "second"], queue.RunningItems(Now).Select(item => item.Id));
        Assert.Equal(count, queue.QuarantinedCount(Now));
        Assert.Equal(0, visits);
    }

    private static HttpAdmissionMutation Claim(int i) => new()
    {
        Action = HttpAdmissionAction.Acquire, Function = "worker", Term = 1, Revision = 1,
        Owner = $"gateway-{i % 3}", Id = $"request-{i}", Incarnation = "pod1"
    };

    private static async Task EnqueueAsync(SlimDataState state, string id = "job")
    {
        await SlimDataInterpreter.DoListLeftPushBatchAsync(new()
        {
            Items = [new() { Key = "Queue:worker", Identifier = id, NowTicks = Now, Value = new byte[] { 42 },
                RetryTimeout = 10, Retries = [1], HttpStatusCodesWorthRetrying = [500, 504] }]
        }, state);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shared_budget_blocks_dequeue_without_consuming_an_attempt(bool useRules)
    {
        var state = Create();
        var policy = Policy;
        Assert.True(Apply(state, policy).Applied);
        await EnqueueAsync(state);
        await EnqueueAsync(state, "job2");
        for (int i = 0; i < 7; i++) Assert.True(Apply(state, Claim(i)).Applied);
        Assert.False(Apply(state, Claim(7)).Applied);
        var dequeue = Claim(8) with { Action = HttpAdmissionAction.Dequeue, Count = 2 };
        Assert.False(Apply(state, dequeue).Applied);
        Assert.All(state.Queues["Queue:worker"], e => Assert.Empty(e.RetryQueueElements));
        Assert.True(Apply(state, policy with { Revision = 2, Pods = [new("10.0.0.1", "pod1", 7, false, !useRules)] }).Applied);
        Assert.True(Apply(state, Claim(1) with { Action = HttpAdmissionAction.Release }).Applied);
        Assert.False(Apply(state, Claim(1) with { Action = HttpAdmissionAction.Release }).Applied);
        Assert.False(Apply(state, Claim(9) with { Revision = 2 }).Applied);
        var result = Apply(state, dequeue with { Revision = 2 });
        Assert.Equal(!useRules, result.Applied);
        if (!useRules) Assert.Single(result.QueueItems!);
        Assert.False(Apply(state, dequeue with { Revision = 2, Id = "next" }).Applied);
        Assert.True(Apply(state, policy with { Revision = 3, Pods = [new("10.0.0.1", "pod1", 0, true, true)] }).Applied);
        Assert.False(Apply(state, dequeue with { Revision = 3 }).Applied);
        Assert.True(Apply(state, policy with { Revision = 4 }).Applied);
        Assert.False(Apply(state, dequeue with { Revision = 4, ValidUntilTicks = Now }).Applied);
    }

    [Fact]
    public void Lower_capacity_and_failover_preserve_uncertain_claims_until_retirement()
    {
        var state = Create();
        var policy = Policy;
        Apply(state, policy);
        Assert.True(Apply(state, Claim(0)).Applied);
        Assert.True(Apply(state, Claim(0) with { Action = HttpAdmissionAction.Uncertain }).Applied);
        Assert.True(Assert.Single(HttpAdmissionStore.Read(state.CapturePayload(), "worker")!.Slots).Uncertain);
        var snapshot = state.Capture();
        state = new(snapshot.Hashsets, snapshot.KeyValues, snapshot.Queues);
        Assert.True(Apply(state, policy with { Term = 2, Maximum = 1 }).Applied);
        Assert.False(Apply(state, Claim(1)).Applied);
        Assert.False(Apply(state, Claim(1) with { Term = 2 }).Applied);
        Assert.False(Apply(state, Claim(0) with { Owner = "new", Action = HttpAdmissionAction.Release }).Applied);
        Assert.True(Apply(state, policy with { Term = 2, Revision = 2, Maximum = 1, Retired = ["pod1"],
            Pods = [new("10.0.0.1", "pod2", 7, true, true)] }).Applied);
        Assert.True(Apply(state, Claim(2) with { Term = 2, Revision = 2, Incarnation = "pod2" }).Applied);
        Assert.False(Apply(state, Claim(0) with { Action = HttpAdmissionAction.Release }).Applied);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Conditional_callback_survives_restart_and_rejects_stale_proofs(bool dlq, bool retry)
    {
        var state = Create();
        if (dlq)
            DeadLetterStateMachine.Apply(new()
            {
                Action = DeadLetterAction.Policy, Function = "worker", NowTicks = Now,
                Policy = new() { Enabled = true, MaxLength = 100, MaxAgeSeconds = 600 }
            }, state);
        Apply(state, Policy);
        await EnqueueAsync(state);
        var pop = Claim(0) with { Action = HttpAdmissionAction.Dequeue };
        Assert.True(Apply(state, pop).Applied);
        var response = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.Response, Id = "job", Function = "worker", Status = 202,
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 0, pop.Id))
        };
        var callback = response with { Action = HttpAdmissionAction.Callback, Source = "Callback", Status = 200 };
        Assert.False(Apply(state, callback with { ProofHash = null }).Applied);
        Assert.True(Apply(state, response).Applied);
        Assert.False(Apply(state, callback with { ProofHash = "" }).Applied);
        long now = Now + TimeSpan.TicksPerSecond;
        if (retry)
        {
            now += TimeSpan.FromSeconds(11).Ticks;
            Assert.False(Apply(state, callback, now).Applied);
            Assert.False(Apply(state, callback with { Source = "LegacyCallback" }, now).Applied);
            Assert.True(Apply(state, pop with { Id = "second" }, now).Applied);
            response = response with { ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 1, "second")) };
            Assert.True(Apply(state, response, now).Applied);
        }
        var snapshot = state.Capture();
        state = new(snapshot.Hashsets, snapshot.KeyValues, snapshot.Queues);
        Apply(state, Policy with { Term = 2, Maximum = 0, Pods = [] }, now);
        if (retry)
        {
            Assert.False(Apply(state, callback, now).Applied);
            Assert.False(Apply(state, callback with { ProofHash = null }, now).Applied);
        }
        Assert.True(Apply(state, callback with { ProofHash = retry ? response.ProofHash : null }, now).Applied);
        Assert.False(Apply(state, callback with { ProofHash = response.ProofHash }, now).Applied);
        Assert.Empty(state.Queues["Queue:worker"]);
    }

    [Fact]
    public void Replication_term_fences_old_leader_even_before_the_new_policy_arrives()
    {
        var state = Create();
        Apply(state, Policy);
        state.ApplyingTerm = 2;
        Assert.False(Apply(state, Claim(0)).Applied);
        Assert.False(Apply(state, Policy with { Revision = 2 }).Applied);
        Assert.True(Apply(state, Policy with { Term = 2 }).Applied);
        Assert.True(Apply(state, Claim(0) with { Term = 2 }).Applied);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unsent_dispatch_restores_the_original_attempt_only_once(bool dlq)
    {
        var state = Create();
        if (dlq)
            DeadLetterStateMachine.Apply(new()
            {
                Action = DeadLetterAction.Policy, Function = "worker", NowTicks = Now,
                Policy = new() { Enabled = true, MaxLength = 100, MaxAgeSeconds = 600 }
            }, state);
        Apply(state, Policy);
        await EnqueueAsync(state);
        var pop = Claim(0) with { Action = HttpAdmissionAction.Dequeue };
        Assert.True(Apply(state, pop).Applied);
        var unsent = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.ReturnUnsent, Id = "job", Function = "worker",
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 0, pop.Id))
        };
        Assert.False(Apply(state, unsent with { ProofHash = "invalid" }).Applied);
        Assert.True(Apply(state, unsent).Applied);
        Assert.Empty(Assert.Single(state.Queues["Queue:worker"]).RetryQueueElements);
        var second = Apply(state, pop with { Id = "replacement" });
        Assert.Equal(0, Assert.Single(second.QueueItems!).TryNumber);
        Assert.False(Apply(state, unsent).Applied);
        Assert.Single(Assert.Single(state.Queues["Queue:worker"]).RetryQueueElements);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(202)]
    public async Task Async_exchange_counts_once_and_a_lost_gateway_cannot_free_the_slot(int status)
    {
        var state = Create();
        var policy = Policy with { Maximum = 2 };
        Apply(state, policy);
        await EnqueueAsync(state);
        var pop = Claim(0) with { Action = HttpAdmissionAction.Dequeue };
        Assert.True(Apply(state, pop).Applied);
        Assert.True(Apply(state, Claim(1)).Applied);
        Assert.False(Apply(state, Claim(2)).Applied);
        long late = Now + TimeSpan.FromSeconds(15).Ticks;
        Apply(state, policy with { Term = 2 }, late);
        Assert.False(Apply(state, Claim(3) with { Term = 2 }, late).Applied);
        var response = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.Response, Id = "job", Function = "worker", Status = status,
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 0, pop.Id))
        };
        var settled = Apply(state, response, late);
        Assert.True(settled.Applied);
        Assert.Null(settled.ElementId);
        Assert.Equal(42, state.Queue("Queue:worker").Find("job")!.Value.Span[0]);
        Assert.False(Apply(state, response, late).Applied);
        Assert.False(Apply(state, response with { Action = HttpAdmissionAction.Callback, Source = "LegacyCallback",
            Status = 200, ProofHash = null }, late).Applied);
        Assert.True(Apply(state, Claim(4) with { Term = 2 }, late).Applied);
        Assert.True(Apply(state, Claim(4) with { Action = HttpAdmissionAction.Release }, late).Applied);
        var retry = Apply(state, pop with { Term = 2, Id = "retry" }, late);
        Assert.Equal(1, Assert.Single(retry.QueueItems!).TryNumber);
    }

    [Fact]
    public async Task Legacy_callback_is_still_valid_when_the_gateway_switches_to_strict()
    {
        var state = Create();
        await EnqueueAsync(state);
        await SlimDataInterpreter.DoListRightPopAsync(new()
        {
            Key = "Queue:worker", NowTicks = Now, Count = 1, IdTransaction = "legacy", ReservedIps = []
        }, state);
        Apply(state, Policy);
        var callback = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.Callback, Source = "Callback", Id = "job", Function = "worker", Status = 200
        };
        Assert.True(Apply(state, callback).Applied);
        Assert.Empty(state.Queues["Queue:worker"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Expired_non_retryable_callback_is_removed_even_when_pop_returns_nothing(bool ordinary, bool unrelated)
    {
        var state = Create();
        Apply(state, Policy);
        await SlimDataInterpreter.DoListLeftPushBatchAsync(new()
        {
            Items = [new() { Key = "Queue:worker", Identifier = "job", NowTicks = Now, Value = new byte[] { 42 },
                RetryTimeout = 10, Retries = [1], HttpStatusCodesWorthRetrying = [500] }]
        }, state);
        var pop = Claim(0) with { Action = HttpAdmissionAction.Dequeue };
        Apply(state, pop);
        Apply(state, new()
        {
            Action = HttpAdmissionAction.Response, Id = "job", Function = "worker", Status = 202,
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 0, pop.Id))
        });
        long now = Now + 12 * TimeSpan.TicksPerSecond;
        var result = new SlimDataBatchOperationResult();
        if (ordinary)
        {
            if (unrelated) Apply(state, Claim(3));
            Apply(state, Policy with { Revision = 2, Maximum = 0, Pods = [] });
            SlimDataInterpreter.Pop(new() { Key = "Queue:worker", TransactionId = "second", NowTicks = now, Count = 1 }, state, result);
        }
        else result = Apply(state, pop with { Id = "second" }, now);
        Assert.Empty(result.QueueItems!);
        Assert.Empty(state.Queues["Queue:worker"]);
        var budget = HttpAdmissionStore.Read(state.CapturePayload(), "worker");
        if (ordinary && !unrelated) Assert.Null(budget);
        else Assert.Empty(budget!.Contracts);
        if (unrelated) Assert.Equal(Claim(3).Id, Assert.Single(budget!.Slots).Id);
    }

    [Fact]
    public async Task Disabled_capture_resets_the_old_callback_flag_for_a_returned_local_retry()
    {
        var state = Create();
        void Capture(bool enabled) => DeadLetterStateMachine.Apply(new()
        {
            Action = DeadLetterAction.Policy, Function = "worker", NowTicks = Now,
            Policy = new() { Enabled = enabled, MaxLength = 100, MaxAgeSeconds = 600 }
        }, state);
        Capture(true);
        await EnqueueAsync(state);
        QueueData Pop(string tx, long now)
        {
            var result = new SlimDataBatchOperationResult();
            SlimDataInterpreter.Pop(new() { Key = "Queue:worker", TransactionId = tx, NowTicks = now, Count = 1 }, state, result);
            return Assert.Single(result.QueueItems!);
        }
        Assert.Equal(0, Pop("first", Now).TryNumber);
        var first = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.WorkerResponse, Id = "job", Function = "worker", Status = 202,
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 0, "first"))
        };
        Assert.True(Apply(state, first).Applied);
        Capture(false);
        Assert.False(Apply(state, first with { Action = HttpAdmissionAction.ReturnUnsent }).Applied);
        long now = Now + 12 * TimeSpan.TicksPerSecond;
        Assert.Equal(1, Pop("second", now).TryNumber);
        Assert.True(Apply(state, first with
        {
            Action = HttpAdmissionAction.ReturnUnsent,
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 1, "second"))
        }, now).Applied);
        Assert.Equal(1, Pop("replacement", now).TryNumber);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Ordinary_worker_success_retires_only_the_superseded_callback(bool unrelatedSlot, bool managed)
    {
        var state = Create();
        if (managed)
            DeadLetterStateMachine.Apply(new()
            {
                Action = DeadLetterAction.Policy, Function = "worker", NowTicks = Now,
                Policy = new() { Enabled = true, MaxLength = 100, MaxAgeSeconds = 600 }
            }, state);
        Apply(state, Policy);
        if (unrelatedSlot) Apply(state, Claim(3));
        await EnqueueAsync(state);
        var pop = Claim(0) with { Action = HttpAdmissionAction.Dequeue };
        Apply(state, pop);
        Assert.True(Apply(state, new()
        {
            Action = HttpAdmissionAction.Response, Id = "job", Function = "worker", Status = 202,
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 0, pop.Id))
        }).Applied);
        Apply(state, Policy with { Revision = 2, Maximum = 0, Pods = [] });
        long now = Now + 10 * TimeSpan.TicksPerSecond;
        SlimDataInterpreter.Pop(new() { Key = "Queue:worker", NowTicks = now, Count = 1, TransactionId = "timeout" }, state, new());
        now += 2 * TimeSpan.TicksPerSecond;
        var result = new SlimDataBatchOperationResult();
        SlimDataInterpreter.Pop(new() { Key = "Queue:worker", NowTicks = now, Count = 1, TransactionId = "retry" }, state, result);
        Assert.Equal(1, Assert.Single(result.QueueItems!).TryNumber);
        var reply = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.WorkerResponse, Id = "job", Function = "worker", Status = 200,
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 1, "retry"))
        };
        Assert.False(Apply(state, reply with { ProofHash = "wrong" }, now).Applied);
        Assert.Single(HttpAdmissionStore.Read(state.CapturePayload(), "worker")!.Contracts);
        var callback = reply with { Action = HttpAdmissionAction.Callback, Source = "LegacyCallback", ProofHash = null };
        var late = callback with { ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 0, pop.Id)) };
        Assert.False(Apply(state, callback, now).Applied);
        Assert.False(Apply(state, late, now).Applied);
        Assert.True(Apply(state.Fork(), reply, now).Applied);
        Assert.True(Apply(state, reply with { Status = 202 }, now).Applied);
        var snapshot = state.CapturePayload();
        state = new(snapshot.Hashsets, snapshot.KeyValues, snapshot.Queues);
        Assert.False(Apply(state, callback, now).Applied);
        Assert.False(Apply(state, late, now).Applied);
        Assert.True(Apply(state, callback with { ProofHash = reply.ProofHash }, now).Applied);
        Assert.Empty(state.Queue("Queue:worker").Items);
        var budget = HttpAdmissionStore.Read(state.CapturePayload(), "worker");
        if (unrelatedSlot)
        {
            Assert.Empty(budget!.Contracts);
            Assert.Equal(Claim(3).Id, Assert.Single(budget.Slots).Id);
        }
        else Assert.Null(budget);
    }

    [Fact]
    public async Task Returning_a_superseding_attempt_keeps_the_next_delivery_and_rejects_the_original_proof()
    {
        var state = Create();
        Apply(state, Policy);
        await EnqueueAsync(state);
        await EnqueueAsync(state, "B");
        var pop = Claim(0) with { Action = HttpAdmissionAction.Dequeue };
        Apply(state, pop);
        Assert.True(Apply(state, new()
        {
            Action = HttpAdmissionAction.Response, Id = "job", Function = "worker", Status = 202,
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 0, pop.Id))
        }).Applied);
        long now = Now + 12 * TimeSpan.TicksPerSecond;
        var next = Apply(state, pop with { Id = "new", Count = 2 }, now);
        Assert.Equal(["job", "B"], next.QueueItems!.Select(x => x.Id));
        var release = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.ReturnUnsent, Id = "job", Function = "worker",
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 1, "new"))
        };
        Assert.True(Apply(state, release, now).Applied);
        Assert.False(Apply(state, release, now).Applied);
        Assert.True(state.Queue("Queue:worker").Find("B")!.IsRunning(now));
        Assert.Equal(QueueElementState.Available, state.Queue("Queue:worker").Find("job")!.GetState(now));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Filtered_202_releases_an_expired_retry_across_completion_boundaries(bool grouped)
    {
        var state = Create();
        DeadLetterStateMachine.Apply(new()
        {
            Action = DeadLetterAction.Policy, Function = "worker", NowTicks = Now, Policy = new() { Enabled = false }
        }, state);
        var pop = Policy with { Action = HttpAdmissionAction.DequeueFiltered };
        foreach (string id in new[] { "A", "B", "C" })
        {
            await EnqueueAsync(state, id);
            Assert.True(Apply(state, pop with { Id = id }, id == "A" ? Now : Now + 5 * TimeSpan.TicksPerSecond).Applied);
        }
        long now = Now + 12 * TimeSpan.TicksPerSecond;
        var commands = new[] { "B", "A", "C" }.Select(id => new SlimDataBatchOperation
        {
            Key = "Queue:worker", Kind = SlimDataBatchOperationKind.HttpAdmission, NowTicks = now, RequestId = id,
            Value = MemoryPackPayload.Serialize(new HttpAdmissionMutation
            {
                Function = "worker", Action = HttpAdmissionAction.WorkerResponse, Id = id, Status = id == "A" ? 202 : 200,
                ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", id, 0, id))
            })
        }).ToArray();
        foreach (var run in commands.Chunk(grouped ? 3 : 1))
        {
            var results = new SlimDataBatchOperationResult[run.Length];
            Assert.Equal(run.Length, HttpAdmissionStore.ApplyRun(run, 0, results, state));
            Assert.All(results, r => Assert.True(r.Applied));
        }
        Assert.Equal(504, Assert.Single(Assert.Single(state.Queue("Queue:worker").Items).RetryQueueElements).HttpCode);
        Assert.False(Apply(state, new()
        {
            Action = HttpAdmissionAction.Callback, Source = "LegacyCallback", Function = "worker", Id = "A", Status = 200
        }, now).Applied);
    }

    [Fact]
    public async Task Disabled_dlq_completion_run_only_prunes_transitioned_proofs()
    {
        var state = Create();
        Apply(state, Policy);
        DeadLetterStateMachine.Apply(new()
        {
            Action = DeadLetterAction.Policy, Function = "worker", NowTicks = Now,
            Policy = new() { Enabled = false, MaxLength = 100, MaxAgeSeconds = 600 }
        }, state);
        await EnqueueAsync(state, "held");
        var pop = Claim(0) with { Action = HttpAdmissionAction.Dequeue };
        Apply(state, pop);
        long now = Now + 12 * TimeSpan.TicksPerSecond;
        foreach (string id in new[] { "one", "two", "three" }) await EnqueueAsync(state, id);
        Assert.Equal(3, Apply(state, pop with { Id = "batch", Count = 3 }, now).QueueItems!.Length);
        var original = state.CapturePayload();
        state = new(original.Hashsets, original.KeyValues, original.Queues);
        string[] ids = ["three", "one", "one", "two"];
        var commands = ids.Select((id, i) => new SlimDataBatchOperation
        {
            Key = "Queue:worker", Kind = SlimDataBatchOperationKind.HttpAdmission, NowTicks = now + i,
            RequestId = $"op-{i}", Value = MemoryPackPayload.Serialize(new HttpAdmissionMutation
            {
                Function = "worker", Action = HttpAdmissionAction.Response, Id = id, Status = 200,
                ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", id, 0, "batch"))
            })
        }).ToArray();
        var results = new SlimDataBatchOperationResult[commands.Length];
        Assert.Equal(commands.Length, HttpAdmissionStore.ApplyRun(commands, 0, results, state, out int visits,
            out int decoded, out int written));
        Assert.Equal(0, visits);
        Assert.Equal(6, decoded);
        Assert.Equal(state.KeyValues[HttpAdmissionStore.Prefix + "worker"].Length, written);
        Assert.Equal([true, true, false, true], results.Select(r => r.Applied));
        Assert.Equal(4, original.Queue("Queue:worker").Count);
        Assert.Equal("held", Assert.Single(state.Queue("Queue:worker").Items).Id);
        var saved = state.CapturePayload();
        var restored = new SlimDataState(saved.Hashsets, saved.KeyValues, saved.Queues);
        Assert.Equal(4, HttpAdmissionStore.Read(original, "worker")!.Contracts.Count);
        var current = HttpAdmissionStore.Read(restored.CapturePayload(), "worker")!;
        Assert.Single(current.Slots);
        Assert.Single(current.Contracts);
        Assert.True(HttpAdmissionStore.PendingReturn(current, "held"));
    }

    [Fact]
    public async Task Staged_sweep_revisits_only_a_newly_settled_proof_and_new_deadlines()
    {
        var state = Create();
        Apply(state, Policy);
        DeadLetterStateMachine.Apply(new()
        {
            Action = DeadLetterAction.Policy, Function = "worker", NowTicks = Now, Policy = new() { Enabled = false }
        }, state);
        var pop = Claim(0) with { Action = HttpAdmissionAction.Dequeue };
        foreach (string id in new[] { "hold", "late", "later", "one", "two", "three" })
        {
            await EnqueueAsync(state, id);
            int seconds = id switch { "hold" or "late" => 0, "later" => 3, _ => 5 };
            Apply(state, pop with { Id = id }, Now + seconds * TimeSpan.TicksPerSecond);
        }
        var entries = new[] { ("one", 11), ("late", 12), ("two", 10), ("three", 14) };
        var commands = entries.Select(pair => new SlimDataBatchOperation
        {
            Key = "Queue:worker", Kind = SlimDataBatchOperationKind.HttpAdmission,
            NowTicks = Now + pair.Item2 * TimeSpan.TicksPerSecond, RequestId = pair.Item1,
            Value = MemoryPackPayload.Serialize(new HttpAdmissionMutation
            {
                Function = "worker", Action = HttpAdmissionAction.Response, Id = pair.Item1, Status = 200,
                ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", pair.Item1, 0, pair.Item1))
            })
        }).ToArray();
        var results = new SlimDataBatchOperationResult[commands.Length];
        Assert.Equal(4, HttpAdmissionStore.ApplyRun(commands, 0, results, state, out int visits));
        Assert.Equal(1, visits);
        Assert.All(results, result => Assert.True(result.Applied));
        var queue = state.Queue("Queue:worker");
        Assert.Equal(504, Assert.Single(queue.Find("late")!.RetryQueueElements).HttpCode);
        Assert.Equal(0, Assert.Single(queue.Find("hold")!.RetryQueueElements).EndTimeStamp);
        Assert.Equal(0, Assert.Single(queue.Find("later")!.RetryQueueElements).EndTimeStamp);
    }

    [Fact]
    public void Strict_coalesces_ordered_claims_and_restores_only_outstanding_slots()
    {
        var state = Create();
        Apply(state, Policy with { Maximum = 2 });
        HttpAdmissionMutation[] mutations = [
            Claim(0), Claim(1), Claim(2),
            Claim(0) with { Action = HttpAdmissionAction.Uncertain },
            Claim(1) with { Action = HttpAdmissionAction.Release },
            Claim(2), Policy with { Revision = 2, Maximum = 1 }
        ];
        var commands = mutations.Select((m, i) => new SlimDataBatchOperation
        {
            Kind = SlimDataBatchOperationKind.HttpAdmission, Key = "Queue:worker", NowTicks = Now + i,
            RequestId = $"op-{i}", Value = MemoryPackPayload.Serialize(m)
        }).ToArray();
        var results = new SlimDataBatchOperationResult[commands.Length];
        Assert.Equal(6, HttpAdmissionStore.ApplyRun(commands, 0, results, state));
        Assert.Equal([true, true, false, true, true, true], results.Take(6).Select(r => r.Applied));
        Assert.Equal(commands.Take(6).Select(c => c.RequestId), results.Take(6).Select(r => r.RequestId));
        Assert.Equal(7, HttpAdmissionStore.ApplyRun(commands, 6, results, state));
        Assert.True(results[6].Applied);

        var snapshot = state.Capture();
        var restored = new SlimDataState(snapshot.Hashsets, snapshot.KeyValues, snapshot.Queues);
        var budget = HttpAdmissionStore.Read(restored.CapturePayload(), "worker")!;
        Assert.Equal(1, budget.Maximum);
        Assert.Equal([Claim(0).Id, Claim(2).Id], budget.Grants.Select(s => s.Id));
        Assert.True(budget.Grants[0].Uncertain);
        Assert.False(budget.Grants[1].Uncertain);
        Assert.Equal(Now + 5, budget.Grants[1].CountFromTicks);
        Assert.True(Apply(restored, Claim(2) with { Action = HttpAdmissionAction.Release }).Applied);
        Assert.False(Apply(restored, Claim(3) with { Revision = 2 }).Applied);
    }

    [Fact]
    public async Task Contiguous_operations_respect_policy_barriers_committed_times_and_producer_replay()
    {
        var state = Create();
        await EnqueueAsync(state);
        var pop = Claim(0) with { Action = HttpAdmissionAction.Dequeue };
        var response = new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.Response, Id = "job", Function = "worker", Status = 202,
            ProofHash = StreamPublication.HashText(StreamPublication.Token("worker", "job", 0, pop.Id))
        };
        var callback = response with { Action = HttpAdmissionAction.Callback, Source = "Callback", Status = 200 };
        var policy = Policy with { Maximum = 1 };
        HttpAdmissionMutation[] operations = [policy, Claim(1), Claim(2),
            Claim(1) with { Action = HttpAdmissionAction.Release }, pop, response,
            callback with { ProofHash = "bad" }, callback, policy with { Revision = 2 }, Claim(3)];
        var request = new SlimDataCommandBatchRequest
        {
            ProducerId = "producer", GenerationId = "generation", Sequence = 1, RequestId = "request",
            Operations = operations.Select((m, i) => new SlimDataBatchOperation
            {
                Kind = SlimDataBatchOperationKind.HttpAdmission, Key = "Queue:worker", RequestId = $"op-{i}",
                NowTicks = Now + i, Value = MemoryPackPayload.Serialize(m)
            }).ToArray()
        };
        var command = new ExecuteBatchCommand { Payload = SlimDataRaftBatchEnvelopeCodec.Serialize(new() { Requests = [request] }) };
        foreach (bool duplicate in new[] { false, true })
        {
            var context = new SlimDataCommandBatchContext();
            await SlimDataInterpreter.DoExecuteBatchAsync(command, state, context);
            var batch = Assert.Single(context.Responses);
            Assert.Equal(duplicate, batch.Duplicate);
            Assert.Equal([true, true, false, true, true, true, false, true, true, false], batch.Results.Select(r => r.Applied));
            Assert.Equal(Now + 4, Assert.Single(batch.Results[4].QueueItems!).LastRetryTimeTicks);
            Assert.Equal("job", batch.Results[7].ElementId);
            Assert.Empty(state.Queues["Queue:worker"]);
        }
    }
}
