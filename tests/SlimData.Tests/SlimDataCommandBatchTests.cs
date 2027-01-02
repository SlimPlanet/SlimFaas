using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using MemoryPack;
using SlimData.Commands;

namespace SlimData.Tests;

public sealed class SlimDataCommandBatchTests
{
    [Fact]
    public async Task Shutdown_resolves_the_head_producer_even_during_coalescing()
    {
        var cluster = Moq.Mock.Of<DotNext.Net.Cluster.Consensus.Raft.IRaftCluster>();
        for (int i = 0; i < 32; i++)
        {
            var coordinator = new SlimDataCommandBatchCoordinator(cluster,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SlimDataCommandBatchCoordinator>.Instance);
            var pending = coordinator.EnqueueAsync(NewRequest(KeyValue("set", "key", "value")), 100,
                CancellationToken.None);
            await Task.Yield();
            await coordinator.DisposeAsync();
            var failure = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.NotNull(failure);
            Assert.IsNotType<TimeoutException>(failure);
            Assert.Equal(0, coordinator.GetStatistics().QueueRequests);
            Assert.Equal(0, coordinator.GetStatistics().QueueBytes);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task Pop_reports_zero_based_attempt_and_only_marks_the_final_delivery(int completedAttempts, bool lastTry)
    {
        long now = new DateTime(2026, 11, 8, 12, 0, 0, DateTimeKind.Utc).Ticks;
        SlimDataState state = NewState();
        var tries = Enumerable.Range(0, completedAttempts)
            .Select(index => new QueueHttpTryElement(now - (10 * TimeSpan.TicksPerSecond),
                $"previous-{index}", now - (5 * TimeSpan.TicksPerSecond), 500))
            .ToImmutableArray();
        state.Queues = state.Queues.SetItem("queue", [new QueueElement(new byte[] { 42 }, "element", now, 30, [1, 2], tries, [500])]);
        SlimDataBatchOperation pop = Operation(SlimDataBatchOperationKind.ListRightPop, "pop", "queue");
        pop.TransactionId = "current-delivery";
        pop.Count = 1;
        pop.NowTicks = now;

        SlimDataCommandBatchResponse response = await ApplyAsync(state, NewRequest(pop));

        QueueData delivery = Assert.Single(Assert.Single(response.Results).QueueItems!);
        Assert.Equal(completedAttempts, delivery.TryNumber);
        Assert.Equal(lastTry, delivery.IsLastTry);
        Assert.Equal(completedAttempts + 1, Assert.Single(state.Queues["queue"]).NumberOfTries());
    }

    [Fact]
    public async Task Push_and_partial_pop_share_one_entry_and_replay_after_snapshot_without_a_second_attempt()
    {
        const string key = "Queue:jobs";
        var pushes = Enumerable.Range(0, 4).Select(i => new SlimDataBatchOperation
        {
            Kind = SlimDataBatchOperationKind.ListLeftPush, Key = key,
            ElementId = $"id-{i}", RequestId = $"push-{i}", NowTicks = 10,
            Value = [(byte)i, 255], RetryTimeoutSeconds = 60,
            Retries = i == 2 ? [3] : [1, 2], HttpStatusRetries = [500, 503]
        }).ToArray();
        var pop = Operation(SlimDataBatchOperationKind.ListRightPop, "pop", key);
        pop.Count = 2;
        pop.TransactionId = "tx";
        pop.ReservedIps = ["pod-b", "pod-d"];
        pop.NowTicks = 11;
        var consumer = NewRequest(pop);
        consumer.ProducerId = "consumer";
        consumer.RequestId = "dequeue";
        var command = new ExecuteBatchCommand
        {
            Payload = SlimDataRaftBatchEnvelopeCodec.Serialize(new()
            {
                Requests = [NewRequest(pushes), consumer]
            })
        };
        var original = NewState();
        var earlier = original.Capture();
        await ApplyAndCheck(original, false);
        Assert.Empty(earlier.Indexes);
        await ApplyAndCheck(NewState(), false);

        await using var stream = new MemoryStream();
        await SlimDataSnapshotSerializer.WriteAsync(DotNext.IO.IAsyncBinaryWriter.Create(stream, new byte[256]),
            original.Capture(), CancellationToken.None);
        stream.Position = 0;
        var restored = NewState();
        restored.Replace(await SlimDataSnapshotSerializer.ReadAsync(
            DotNext.IO.IAsyncBinaryReader.Create(stream, new byte[256]), CancellationToken.None));
        await ApplyAndCheck(restored, true);

        async Task ApplyAndCheck(SlimDataState state, bool duplicate)
        {
            var context = new SlimDataCommandBatchContext();
            await SlimDataInterpreter.DoExecuteBatchAsync(command, state, context);
            Assert.All(context.Responses, r => Assert.Equal(duplicate, r.Duplicate));
            var deliveries = Assert.Single(context.Responses[1].Results).QueueItems!;
            Assert.Equal(["id-0", "id-1"], deliveries.Select(d => d.Id));
            Assert.Equal(pop.ReservedIps, deliveries.Select(d => d.ReservedIp));
            var queue = state.Queue(key);
            Assert.Equal(4, queue.Count);
            Assert.Equal(8, queue.Bytes);
            Assert.Equal(["id-2", "id-3"], queue.Ready(11, 4).Select(d => d.Id));
            Assert.Equal(["id-0", "id-1"], queue.Transaction("tx").Select(d => d.Id));
            for (int i = 0; i < pushes.Length; i++)
            {
                var item = queue.Find(pushes[i].ElementId)!;
                Assert.Equal(pushes[i].Value, item.Value.ToArray());
                Assert.Equal(pushes[i].Retries, item.TimeoutRetriesSeconds);
                Assert.True(item.HttpStatusRetries.SetEquals(pushes[i].HttpStatusRetries));
                Assert.Equal(i < 2 ? 1 : 0, item.NumberOfTries());
                if (i < 2) Assert.Equal(pop.ReservedIps[i], item.GetLastReservedIp());
            }
        }
    }

    [Fact]
    public async Task Push_runs_keep_old_views_and_deduplicate_only_within_their_queue()
    {
        static SlimDataBatchOperation Push(string key, string id, byte value) => new()
        {
            Kind = SlimDataBatchOperationKind.ListLeftPush,
            Key = key, ElementId = id, RequestId = $"push-{value}", NowTicks = 10,
            Value = [value], Retries = [1, 2], HttpStatusRetries = [500, 503]
        };

        var state = NewState();
        var initial = IndexedQueue.Empty.Append([Push("a", "old", 0)]);
        state.Queues = state.Queues.SetItem("a", initial.Items.ToImmutableArray());
        var earlier = state.Capture();
        var response = await ApplyAsync(state, NewRequest(
            Push("a", "old", 1), Push("a", "one", 2), Push("a", "one", 3),
            Push("b", "one", 4), Push("a", "two", 5), Push("a", "three", 6)));
        Assert.Equal(6, response.Results.Length);
        Assert.Equal([0, 2, 5, 6], state.Queue("a").Ready(10, 10).Select(e => (int)e.Value.Span[0]));
        Assert.Equal(4, Assert.Single(state.Queue("b").Items).Value.Span[0]);
        Assert.Equal(4, state.Queue("a").Bytes);
        Assert.Equal("old", Assert.Single(earlier.Indexes["a"].Items).Id);
        Assert.Single(earlier.Indexes);

        var first = Push("c", "one", 1);
        var second = Push("c", "two", 2);
        var different = Push("c", "three", 3);
        different.HttpStatusRetries = [429];
        var appended = initial.Append([first, second, different]);
        first.Retries[0] = 60;
        second.HttpStatusRetries[0] = 400;
        Assert.Single(initial.Items);
        Assert.Same(appended, appended.Append([first, second]));
        Assert.Equal(new[] { 1, 2 }, appended.Find("one")!.TimeoutRetriesSeconds);
        Assert.Equal(new[] { 1, 2 }, appended.Find("two")!.TimeoutRetriesSeconds);
        Assert.True(appended.Find("two")!.HttpStatusRetries.SetEquals([500, 503]));
        Assert.True(appended.Find("three")!.HttpStatusRetries.SetEquals([429]));
    }

    [Fact]
    public async Task Pop_results_include_only_the_running_transaction_and_keep_payload_ownership_and_order()
    {
        long now = DateTime.UtcNow.Ticks;
        byte[] owned = [1, 2];
        byte[] sliced = [9, 3, 4, 9];
        var state = NewState();
        state.Queues = state.Queues.SetItem("queue",
        [
            new(owned, "a", now, 30, [], [new(now, "selected")], []),
            new(new byte[] { 7 }, "other", now, 30, [], [new(now, "other")], []),
            new(new ReadOnlyMemory<byte>(sliced, 1, 2), "b", now, 30, [], [new(now, "selected")], []),
            new(new byte[] { 8 }, "available", now, 30, [], [], [])
        ]);
        var pop = Operation(SlimDataBatchOperationKind.ListRightPop, "pop", "queue");
        pop.TransactionId = "selected"; pop.NowTicks = now; pop.Count = 0;
        var response = await ApplyAsync(state, NewRequest(pop));
        var items = response.Results[0].QueueItems!;
        Assert.Equal(new[] { "a", "b" }, items.Select(item => item.Id));
        Assert.Same(owned, items[0].Data);
        Assert.Equal(new byte[] { 3, 4 }, items[1].Data);
        Assert.NotSame(sliced, items[1].Data);
    }

    [Fact]
    public async Task Composite_batch_applies_set_delete_set_in_request_order()
    {
        var state = NewState();
        var request = NewRequest(
            KeyValue("set-1", "key", "first"),
            Operation(SlimDataBatchOperationKind.DeleteKeyValue, "delete", "key"),
            KeyValue("set-2", "key", "second"));

        var response = await ApplyAsync(state, request);

        Assert.Equal("second", Encoding.UTF8.GetString(state.KeyValues["key"].Span));
        Assert.All(response.Results, static result => Assert.True(result.Applied));
    }

    [Fact]
    public async Task Composite_batch_applies_hashset_then_hash_delete_in_request_order()
    {
        var state = NewState();
        var add = Operation(SlimDataBatchOperationKind.AddHashSet, "hash-set", "hash");
        add.HashValues = new Dictionary<string, byte[]>
        {
            ["keep"] = [1],
            ["remove"] = [2]
        };
        var delete = Operation(SlimDataBatchOperationKind.DeleteHashSet, "hash-delete", "hash");
        delete.DictionaryKey = "remove";

        await ApplyAsync(state, NewRequest(add, delete));

        Assert.True(state.Hashsets["hash"].ContainsKey("keep"));
        Assert.False(state.Hashsets["hash"].ContainsKey("remove"));
    }

    [Fact]
    public async Task Composite_batch_applies_push_pop_callback_in_request_order()
    {
        var state = NewState();
        var push = Operation(SlimDataBatchOperationKind.ListLeftPush, "push", "queue");
        push.ElementId = "element";
        push.Value = [42];
        push.RetryTimeoutSeconds = 30;
        push.Retries = [1];
        push.HttpStatusRetries = [500];
        push.NowTicks = 100;

        var pop = Operation(SlimDataBatchOperationKind.ListRightPop, "pop", "queue");
        pop.TransactionId = "transaction";
        pop.Count = 1;
        pop.NowTicks = 101;

        var callback = Operation(SlimDataBatchOperationKind.ListCallback, "callback", "queue");
        callback.CallbackItems =
        [
            new QueueItemStatus("element", SlimDataInterpreter.DeleteFromQueueCode)
        ];
        callback.NowTicks = 102;

        var response = await ApplyAsync(state, NewRequest(push, pop, callback));

        Assert.Equal("element", Assert.Single(response.Results[1].QueueItems!).Id);
        Assert.Empty(state.Queues["queue"]);
    }

    [Fact]
    public async Task Composite_batch_coalesces_adjacent_pushes_without_changing_fifo_or_deduplication()
    {
        var state = NewState();
        SlimDataBatchOperation[] pushes = Enumerable.Range(0, 64)
            .Select(index =>
            {
                var operation = Operation(
                    SlimDataBatchOperationKind.ListLeftPush,
                    $"push-{index}",
                    "queue");
                operation.ElementId = $"element-{index}";
                operation.Value = [(byte)index];
                operation.RetryTimeoutSeconds = 30;
                return operation;
            })
            .ToArray();
        var duplicate = Operation(SlimDataBatchOperationKind.ListLeftPush, "duplicate", "queue");
        duplicate.ElementId = "element-0";
        duplicate.Value = [255];
        var callback = Operation(SlimDataBatchOperationKind.ListCallback, "callback", "queue");
        callback.CallbackItems = Enumerable.Range(0, 64)
            .Where(static index => index % 2 == 0)
            .Select(index => new QueueItemStatus(
                $"element-{index}",
                SlimDataInterpreter.DeleteFromQueueCode))
            .ToArray();

        SlimDataCommandBatchResponse response = await ApplyAsync(
            state,
            NewRequest([.. pushes, duplicate, callback]));

        Assert.Equal(66, response.Results.Length);
        Assert.Equal(
            Enumerable.Range(0, 64).Where(static index => index % 2 != 0).Select(index => $"element-{index}"),
            state.Queues["queue"].Select(static element => element.Id));
        Assert.DoesNotContain(state.Queues["queue"], static element => element.Value.Span[0] == 255);
    }

    [Fact]
    public async Task Pop_response_reuses_the_full_queue_payload_buffer_without_a_replica_side_copy()
    {
        var state = NewState();
        var push = Operation(SlimDataBatchOperationKind.ListLeftPush, "push", "queue");
        push.ElementId = "element";
        push.Value = new byte[256 * 1024];
        push.RetryTimeoutSeconds = 30;
        var pop = Operation(SlimDataBatchOperationKind.ListRightPop, "pop", "queue");
        pop.TransactionId = "transaction";
        pop.Count = 1;
        pop.NowTicks = 2;

        SlimDataCommandBatchResponse response = await ApplyAsync(state, NewRequest(push, pop));

        Assert.True(MemoryMarshal.TryGetArray(
            state.Queues["queue"][0].Value,
            out ArraySegment<byte> stored));
        Assert.Same(stored.Array, Assert.Single(response.Results[1].QueueItems!).Data);
    }

    [Fact]
    public async Task Retried_composite_batch_returns_cached_response_without_incrementing_twice()
    {
        var state = NewState();
        var increment = Operation(SlimDataBatchOperationKind.KeyValue, "increment", "counter");
        increment.KeyValueOperation = KeyValueOperation.IncrementInteger;
        increment.IntegerDelta = 1;
        increment.NowTicks = 100;
        var request = NewRequest(increment);

        var first = await ApplyAsync(state, request);
        var duplicate = await ApplyAsync(state, request);

        Assert.Equal(1, Assert.Single(first.Results).KeyValueResult!.IntegerValue);
        Assert.True(duplicate.Duplicate);
        Assert.Equal(1, Assert.Single(duplicate.Results).KeyValueResult!.IntegerValue);
        Assert.Equal("1", Encoding.UTF8.GetString(state.KeyValues["counter"].Span));
    }

    [Theory]
    [InlineData(65536)]
    [InlineData(1048576)]
    public async Task Large_cached_pop_survives_legacy_replay_then_next_sequence_without_a_second_delivery(int payloadBytes)
    {
        var state = NewState();
        byte[] payload = Enumerable.Range(0, payloadBytes).Select(static index => (byte)(index % 251)).ToArray();
        state.Queues = state.Queues.SetItem("queue",
            [new QueueElement(payload, "element", 1, 30, [], [], [])]);
        var pop = Operation(SlimDataBatchOperationKind.ListRightPop, "pop", "queue");
        pop.TransactionId = "transaction";
        pop.Count = 1;
        pop.NowTicks = 2;
        var request = NewRequest(pop);
        SlimDataCommandBatchResponse first = await ApplyAsync(state, request);

        // A pre-upgrade snapshot contains the original generated format. Replay
        // must return that exact receipt without executing the pop a second time.
        string sessionKey = SlimDataCommandBatchValidator.ProducerSessionKeyPrefix + request.ProducerId;
        var legacySession = new SlimDataProducerSession
        {
            GenerationId = request.GenerationId,
            Sequence = request.Sequence,
            RequestId = request.RequestId,
            Response = MemoryPackSerializer.Serialize(first)
        };
        state.KeyValues = state.KeyValues.SetItem(sessionKey, MemoryPackSerializer.Serialize(legacySession));

        SlimDataCommandBatchResponse duplicate = await ApplyAsync(state, request);

        Assert.True(duplicate.Duplicate);
        Assert.Equal(payload, Assert.Single(Assert.Single(duplicate.Results).QueueItems!).Data);
        Assert.Single(Assert.Single(state.Queues["queue"]).RetryQueueElements);

        var next = NewRequest(KeyValue("set", "key", "next"));
        next.Sequence = 2;
        next.RequestId = "batch-2";
        SlimDataCommandBatchResponse applied = await ApplyAsync(state, next);
        Assert.False(applied.SequenceGap);
        Assert.False(applied.Duplicate);
        Assert.Equal("next", Encoding.UTF8.GetString(state.KeyValues["key"].Span));
        SlimDataProducerSession restored = MemoryPackPayload.Deserialize<SlimDataProducerSession>(state.KeyValues[sessionKey].Span)!;
        Assert.Equal(2, restored.Sequence);
        Assert.Equal("batch-2", restored.RequestId);
        Assert.Single(Assert.Single(state.Queues["queue"]).RetryQueueElements);
    }

    [Fact]
    public async Task Sequence_gap_is_rejected_without_applying_mutations()
    {
        var state = NewState();
        var request = NewRequest(KeyValue("set", "key", "value"));
        request.Sequence = 2;

        var response = await ApplyAsync(state, request);

        Assert.True(response.SequenceGap);
        Assert.Equal(1, response.ExpectedSequence);
        Assert.False(state.KeyValues.ContainsKey("key"));
    }

    [Fact]
    public async Task Directory_batch_roundtrip_and_cached_receipt_preserve_activation_on_three_replicas()
    {
        long now = DateTime.UtcNow.Ticks;
        string incarnation = Guid.NewGuid().ToString("N"), id = Guid.NewGuid().ToString("N");
        var operations = new[] { WebSocketDirectoryAction.StartNode, WebSocketDirectoryAction.Reserve, WebSocketDirectoryAction.Activate }
            .Select(action =>
            {
                var operation = Operation(SlimDataBatchOperationKind.WebSocketDirectory, action.ToString(), WebSocketDirectoryStore.Key);
                operation.Value = WebSocketDirectoryStore.SerializeMutation(new()
                {
                    Action = action, Node = "owner", Incarnation = incarnation, NowTicks = now, ConnectionId = id,
                    Function = "worker", Configuration = "{}", Fingerprint = new string('A', 64),
                    RelaySecret = Convert.ToBase64String(new byte[32])
                });
                return operation;
            }).ToArray();
        var request = NewRequest(operations);
        foreach (var state in new[] { NewState(), NewState(), NewState() })
        {
            var first = await ApplyAsync(state, request);
            Assert.All(first.Results, result => Assert.Equal(200, result.WebSocketDirectoryResult!.Status));
            Assert.Equal(id, Assert.Single(WebSocketDirectoryStore.Connections(state.CapturePayload(), now)).Id);
            var duplicate = await ApplyAsync(state, request);
            Assert.True(duplicate.Duplicate);
            Assert.All(duplicate.Results, result => Assert.Equal(200, result.WebSocketDirectoryResult!.Status));
            Assert.Single(WebSocketDirectoryStore.Connections(state.CapturePayload(), now));
        }
    }

    [Fact]
    public async Task Identical_composite_command_produces_identical_state_on_three_replicas()
    {
        var request = NewRequest(
            KeyValue("set", "key", "value"),
            Operation(SlimDataBatchOperationKind.DeleteKeyValue, "delete", "missing"));
        var states = new[] { NewState(), NewState(), NewState() };

        foreach (var state in states)
            await ApplyAsync(state, request);

        var expected = states[0].KeyValues
            .OrderBy(static item => item.Key)
            .Select(static item => (item.Key, Value: Convert.ToHexString(item.Value.Span)))
            .ToArray();
        foreach (var state in states.Skip(1))
        {
            Assert.Equal(
                expected,
                state.KeyValues
                    .OrderBy(static item => item.Key)
                    .Select(static item => (item.Key, Value: Convert.ToHexString(item.Value.Span)))
                    .ToArray());
        }
    }

    [Theory]
    [InlineData(SlimDataBatchOperationKind.ListLeftPush, true)]
    [InlineData(SlimDataBatchOperationKind.ListRightPop, true)]
    [InlineData(SlimDataBatchOperationKind.ListCallback, true)]
    [InlineData(SlimDataBatchOperationKind.KeyValue, false)]
    [InlineData(SlimDataBatchOperationKind.AddHashSet, false)]
    public void Queue_signal_classifier_only_selects_durable_queue_mutations(
        SlimDataBatchOperationKind kind,
        bool expected)
    {
        var envelope = new SlimDataRaftBatchEnvelope
        {
            Requests = [NewRequest(Operation(kind, "operation", "key"))]
        };

        Assert.Equal(expected, SlimDataCommandBatchCoordinator.ContainsQueueMutation(envelope));
    }

    private static async Task<SlimDataCommandBatchResponse> ApplyAsync(
        SlimDataState state,
        SlimDataCommandBatchRequest request)
    {
        var context = new SlimDataCommandBatchContext();
        var command = new ExecuteBatchCommand
        {
            Payload = SlimDataRaftBatchEnvelopeCodec.Serialize(new SlimDataRaftBatchEnvelope
            {
                Requests = [request]
            })
        };

        await SlimDataInterpreter.DoExecuteBatchAsync(command, state, context);
        return Assert.Single(context.Responses);
    }

    private static SlimDataCommandBatchRequest NewRequest(params SlimDataBatchOperation[] operations)
        => new()
        {
            ProducerId = "producer-1",
            GenerationId = "generation-1",
            Sequence = 1,
            RequestId = "batch-1",
            Operations = operations
        };

    private static SlimDataBatchOperation KeyValue(
        string requestId,
        string key,
        string value)
    {
        var operation = Operation(SlimDataBatchOperationKind.KeyValue, requestId, key);
        operation.KeyValueOperation = KeyValueOperation.Set;
        operation.Value = Encoding.UTF8.GetBytes(value);
        return operation;
    }

    private static SlimDataBatchOperation Operation(
        SlimDataBatchOperationKind kind,
        string requestId,
        string key)
        => new()
        {
            Kind = kind,
            RequestId = requestId,
            Key = key,
            NowTicks = 1
        };

    private static SlimDataState NewState()
        => new(
            ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
            ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
            ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
}
