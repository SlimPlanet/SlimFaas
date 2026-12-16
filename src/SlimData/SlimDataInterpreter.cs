using System.Runtime.InteropServices;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using DotNext.Net.Cluster.Consensus.Raft.Commands;
using MemoryPack;
using SlimData.Commands;

using ZLinq;

namespace SlimData;

internal sealed class SlimDataStateSnapshot(
    ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>> hashsets,
    ImmutableDictionary<string, ReadOnlyMemory<byte>> keyValues,
    ImmutableDictionary<string, IndexedQueue> indexes)
{
    internal SlimDataStateSnapshot(
        ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>> hashsets,
        ImmutableDictionary<string, ReadOnlyMemory<byte>> keyValues,
        ImmutableDictionary<string, ImmutableArray<QueueElement>> queues)
        : this(hashsets, keyValues, IndexedQueue.Restore(queues, keyValues)) { }

    internal static readonly SlimDataStateSnapshot Empty = new(
        ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
        ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
        ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);

    internal ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>> Hashsets { get; } = hashsets;
    internal ImmutableDictionary<string, ReadOnlyMemory<byte>> KeyValues { get; } = keyValues;
    internal ImmutableDictionary<string, IndexedQueue> Indexes { get; } = indexes;
    private ImmutableDictionary<string, ImmutableArray<QueueElement>>? _export;
    internal ImmutableDictionary<string, ImmutableArray<QueueElement>> Queues => _export ??= IndexedQueue.Export(Indexes);

    internal long PayloadBytes
    {
        get
        {
            long result = 0L;
            foreach (var value in KeyValues.Values)
                result += value.Length;
            foreach (var hashset in Hashsets.Values)
            foreach (var value in hashset.Values)
                result += value.Length;
            foreach (var queue in Indexes.Values)
                result += queue.Bytes;
            return result;
        }
    }
}

public class SlimDataState(
    ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>> hashsets,
    ImmutableDictionary<string, ReadOnlyMemory<byte>> keyValues,
    ImmutableDictionary<string, ImmutableArray<QueueElement>> queues)
{
    private SlimDataStateSnapshot _snapshot = new(hashsets, keyValues, queues);
    internal long ApplyingTerm { get; set; }

    public ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>> Hashsets
    {
        get => Capture().Hashsets;
        set => Update(snapshot => new(value, snapshot.KeyValues, snapshot.Indexes));
    }

    public ImmutableDictionary<string, ReadOnlyMemory<byte>> KeyValues
    {
        get => Capture().KeyValues;
        set => Update(snapshot => new(snapshot.Hashsets, value, snapshot.Indexes));
    }

    public ImmutableDictionary<string, ImmutableArray<QueueElement>> Queues
    {
        get => Capture().Queues;
        set => Update(snapshot => new(snapshot.Hashsets, snapshot.KeyValues, value));
    }

    internal SlimDataStateSnapshot Capture() => Volatile.Read(ref _snapshot);

    internal void Replace(SlimDataStateSnapshot snapshot)
        => Interlocked.Exchange(ref _snapshot, snapshot);

    internal SlimDataState Fork()
    {
        var copy = new SlimDataState(SlimDataStateSnapshot.Empty.Hashsets, SlimDataStateSnapshot.Empty.KeyValues,
            ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty) { ApplyingTerm = ApplyingTerm };
        copy.Replace(Capture());
        return copy;
    }

    internal IndexedQueue Queue(string key) => Capture().Indexes.GetValueOrDefault(key, IndexedQueue.Empty);
    internal void SetQueue(string key, IndexedQueue queue) =>
        Update(snapshot => new(snapshot.Hashsets, snapshot.KeyValues, snapshot.Indexes.SetItem(key, queue)));

    internal void Reset() => Replace(SlimDataStateSnapshot.Empty);

    internal SlimDataPayload CapturePayload()
    {
        var snapshot = Capture();
        return new()
        {
            KeyValues = snapshot.KeyValues,
            Hashsets = snapshot.Hashsets,
            Indexes = snapshot.Indexes
        };
    }

    private void Update(Func<SlimDataStateSnapshot, SlimDataStateSnapshot> update)
    {
        SlimDataStateSnapshot current;
        SlimDataStateSnapshot replacement;
        do
        {
            current = Capture();
            replacement = update(current);
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, replacement, current), current));
    }
}

public sealed class QueueElement
{
    public QueueElement(
        ReadOnlyMemory<byte> value,
        string id,
        long insertTimeStamp,
        int httpTimeoutSeconds,
        ImmutableArray<int> timeoutRetriesSeconds,
        ImmutableArray<QueueHttpTryElement> retryQueueElements,
        ImmutableHashSet<int> httpStatusRetries
    )
    {
        Value = value;
        Id = id;
        InsertTimeStamp = insertTimeStamp;
        HttpTimeoutSeconds = httpTimeoutSeconds;
        TimeoutRetriesSeconds = timeoutRetriesSeconds;
        RetryQueueElements = retryQueueElements;
        HttpStatusRetries = httpStatusRetries;
        HttpTimeoutTicks = (long)httpTimeoutSeconds * TimeSpan.TicksPerSecond;
    }

    internal QueueElement WithAttempts(ImmutableArray<QueueHttpTryElement> attempts) =>
        new(Value, Id, InsertTimeStamp, HttpTimeoutSeconds, TimeoutRetriesSeconds, attempts, HttpStatusRetries);

    internal QueueElement End(long ticks, int status)
    {
        var last = RetryQueueElements[^1];
        return WithAttempts(RetryQueueElements.SetItem(this.NumberOfTries() - 1,
            new(last.StartTimeStamp, last.IdTransaction, ticks, status, last.ReservedIp)));
    }

    public ReadOnlyMemory<byte> Value { get; }
    public string Id { get; }
    public long InsertTimeStamp { get; }
    public int HttpTimeoutSeconds { get; }
    public long HttpTimeoutTicks { get; }

    public ImmutableArray<int> TimeoutRetriesSeconds { get; }
    public ImmutableArray<QueueHttpTryElement> RetryQueueElements { get; set; }
    public ImmutableHashSet<int> HttpStatusRetries { get; }
}

public sealed class QueueHttpTryElement
{
    public QueueHttpTryElement(long startTimeStamp = 0, string idTransaction = "", long endTimeStamp = 0, int httpCode = 0, string reservedIp = "")
    {
        StartTimeStamp = startTimeStamp;
        IdTransaction = idTransaction;
        EndTimeStamp = endTimeStamp;
        HttpCode = httpCode;
        ReservedIp = reservedIp;
    }

    public long StartTimeStamp { get; set; }
    public long EndTimeStamp { get; set; }
    public int HttpCode { get; set; }
    public string IdTransaction { get; set; }
    public string ReservedIp { get; set; }
}

#pragma warning disable CA2252 // DotNext preview APIs (IAsyncBinaryReader, static abstract members)
public static class SlimDataInterpreter
{
    public const int DeleteFromQueueCode = 1000;
    public const string TimeToLivePostfix = ":${__slimfaas_ttl__}$";
    public const string HashsetTtlField = "${__slimfaas_ttl__}$";

    public static string TtlKey(string key) => key + TimeToLivePostfix;

    internal static ValueTask DoListRightPopAsync(ListRightPopCommand listRightPopCommand, SlimDataState slimDataState,
        HttpBudget? strictBudget = null)
    {
        if (!DeadLetterStateMachine.IsManaged(slimDataState, listRightPopCommand.Key))
        {
            DoListRightPopCore(listRightPopCommand, slimDataState, strictBudget);
            return default;
        }
        var staged = slimDataState.Fork();
        DoListRightPopCore(listRightPopCommand, staged, strictBudget);
        slimDataState.Replace(staged.Capture());
        return default;
    }

    private static void DoListRightPopCore(ListRightPopCommand listRightPopCommand, SlimDataState slimDataState,
        HttpBudget? strictBudget)
    {
        DeadLetterStateMachine.SweepQueue(slimDataState, listRightPopCommand.Key, listRightPopCommand.NowTicks, strictBudget);
        var queue = slimDataState.Queue(listRightPopCommand.Key);
        if (queue.Count == 0) return;
        var nowTicks = listRightPopCommand.NowTicks;
        var idTransaction = listRightPopCommand.IdTransaction;
        var maximum = listRightPopCommand.Count;
        string? streamFunction = listRightPopCommand.Key.StartsWith("Queue:", StringComparison.Ordinal)
            ? listRightPopCommand.Key["Queue:".Length..] : null;
        var streamCapacity = streamFunction is null ? null :
            DurableStreamStore.QueueCapacity(slimDataState.CapturePayload(), streamFunction, nowTicks);
        if (streamCapacity is { } capacity)
            maximum = Math.Min(maximum, capacity.Available);

        // Managed queues have already applied their timeout policy in SweepQueue.
        if (queue.HasExpired(nowTicks) && !DeadLetterStateMachine.IsManaged(slimDataState, listRightPopCommand.Key))
        {
            var budget = strictBudget ?? (streamFunction is null ? null :
                HttpAdmissionStore.Read(slimDataState.CapturePayload(), streamFunction));
            bool changed = false;
            foreach (var element in queue.Expired(nowTicks, includeProtected: false))
            {
                if (HttpAdmissionStore.PendingReturn(budget, element.Id)) continue;
                // Strict dequeue preserves the original backoff even if admission was blocked.
                long end = strictBudget is null ? nowTicks : element.GetLastRetryTimeTicks() + element.HttpTimeoutTicks;
                var ended = element.End(end, 504);
                queue = queue.Set(ended);
                if (ended.IsFinished(nowTicks)) changed |= budget?.ForgetReplay(element.Id) == true;
                if (strictBudget is not null || ended.IsFinished(nowTicks))
                    changed |= budget?.Awaiting.Remove(element.Id) == true;
            }
            if (changed && strictBudget is null) HttpAdmissionStore.Save(slimDataState, streamFunction!, budget!);
        }
        foreach (var element in queue.Finished)
            queue = queue.Remove(element.Id);

        queue = queue.Promote(nowTicks);
        if (!queue.HasTransaction(idTransaction))
        {
            var reservedIps = listRightPopCommand.ReservedIps;
            int replicaIndex = 0, i = 0;
            foreach (var element in queue.Ready(nowTicks, maximum))
            {
                string reservedIp = reservedIps is { Count: > 0 } && i < reservedIps.Count ? reservedIps[i] : string.Empty;
                if (streamCapacity is { } shared && reservedIps is { Count: > 0 })
                {
                    bool available = false;
                    while (replicaIndex < reservedIps.Count)
                    {
                        reservedIp = reservedIps[replicaIndex++];
                        if (reservedIp.Length > 0 &&
                            DurableStreamStore.Running(slimDataState.CapturePayload(), streamFunction!, reservedIp) +
                            queue.Running(nowTicks, reservedIp) >= shared.PerReplica)
                            continue;
                        available = true;
                        break;
                    }
                    if (!available)
                        break;
                }
                DeadLetterStateMachine.MarkDispatch(slimDataState, listRightPopCommand.Key, element.Id);
                var attempt = new QueueHttpTryElement(
                    nowTicks,
                    idTransaction,
                    reservedIp: reservedIp);
                var tries = element.RetryQueueElements;
                queue = queue.Set(element.WithAttempts(tries.IsDefault ? [attempt] : tries.Add(attempt)));
                i++;
            }
        }

        slimDataState.SetQueue(listRightPopCommand.Key, queue);
    }

    internal static ValueTask DoListLeftPushBatchAsync(ListLeftPushBatchCommand cmd, SlimDataState state)
    {
        if (cmd.Items is null || cmd.Items.Count == 0) return default;
        var snapshot = state.Capture();
        var queues = snapshot.Indexes;
        foreach (var item in cmd.Items)
        {
            var queue = queues.GetValueOrDefault(item.Key, IndexedQueue.Empty);
            if (queue.Find(item.Identifier) is not null) continue;
            var element = new QueueElement(item.Value, item.Identifier, item.NowTicks, item.RetryTimeout,
                item.Retries?.ToImmutableArray() ?? [], [], item.HttpStatusCodesWorthRetrying?.ToImmutableHashSet() ?? []);
            queues = queues.SetItem(item.Key, queue.Set(element));
        }
        state.Replace(new(snapshot.Hashsets, snapshot.KeyValues, queues));
        return default;
    }

    internal static ValueTask DoListCallbackAsync(ListCallbackCommand cmd, SlimDataState state)
    {
        if (DeadLetterStateMachine.ApplyCallbacks(state, cmd.Key, cmd.CallbackElements, cmd.NowTicks))
            return default;
        var queue = state.Queue(cmd.Key);
        var original = queue;
        foreach (var callback in cmd.CallbackElements)
        {
            var item = queue.Find(callback.Identifier);
            if (item is null) continue;
            if (callback.HttpCode == DeleteFromQueueCode)
                queue = queue.Remove(item.Id);
            else if (item.NumberOfTries() > 0)
            {
                var ended = item.End(cmd.NowTicks, callback.HttpCode);
                queue = ended.IsFinished(cmd.NowTicks) ? queue.Remove(item.Id) : queue.Set(ended);
            }
        }
        if (original != queue) state.SetQueue(cmd.Key, queue);
        return default;
    }

    internal static ValueTask DoListCallbackBatchAsync(ListCallbackBatchCommand batch, SlimDataState state)
    {
        if (batch.Items is null || batch.Items.Count == 0) return default;
        var staged = state.Fork();
        foreach (var item in batch.Items)
            if (item.CallbackElements is { Count: > 0 })
                Apply(DoListCallbackAsync(new()
                {
                    Key = item.Key, NowTicks = item.NowTicks, CallbackElements = item.CallbackElements
                }, staged));
        state.Replace(staged.Capture());
        return default;
    }

    internal static ValueTask DoAddHashSetAsync(AddHashSetCommand cmd, SlimDataState state)
    {
        var hashsets = state.Hashsets;

        if (hashsets.TryGetValue(cmd.Key, out var existing))
        {
            var b = existing.ToBuilder();
            foreach (var kv in cmd.Value) b[kv.Key] = kv.Value;
            
            if (cmd.ExpireAtUtcTicks.HasValue)
            {
                b[HashsetTtlField] = BitConverter.GetBytes(cmd.ExpireAtUtcTicks.Value);
            }
            else
            {
                b.Remove(HashsetTtlField);
            }
            
            hashsets = hashsets.SetItem(cmd.Key, b.ToImmutable());
        }
        else
        {
            var b = cmd.Value.ToImmutableDictionary().ToBuilder();
            if (cmd.ExpireAtUtcTicks.HasValue)
            {
                b[HashsetTtlField] = BitConverter.GetBytes(cmd.ExpireAtUtcTicks.Value);
            }
            hashsets = hashsets.SetItem(cmd.Key, b.ToImmutable());
        }

        state.Hashsets = hashsets;
        return default;
    }

    internal static ValueTask DoAddKeyValueAsync(AddKeyValueCommand cmd, SlimDataState state, object? context = null)
    {
        var items = cmd.EffectiveItems();
        for (var i = 0; i < items.Count; i++)
        {
            var result = ResolveKeyValueResult(context, i) ?? new KeyValueCommandResult();
            ApplyKeyValueItem(items[i], state, result);
        }

        return default;
    }

    private static KeyValueCommandResult? ResolveKeyValueResult(object? context, int index)
    {
        return context switch
        {
            KeyValueCommandResult single when index == 0 => single,
            KeyValueCommandBatchContext batch when index < batch.Results.Length => batch.Results[index],
            IReadOnlyList<KeyValueCommandResult> results when index < results.Count => results[index],
            _ => null
        };
    }

    private static void ApplyKeyValueItem(
        AddKeyValueCommand.BatchItem item,
        SlimDataState state,
        KeyValueCommandResult result)
    {
        switch (item.Operation)
        {
            case KeyValueOperation.Set:
                DoSetKeyValue(item, state, result);
                break;
            case KeyValueOperation.IncrementInteger:
                DoIncrementInteger(item, state, result);
                break;
            case KeyValueOperation.IncrementFloat:
                DoIncrementFloat(item, state, result);
                break;
            default:
                DoInvalidKeyValueOperation(result);
                break;
        }
    }

    private static void DoSetKeyValue(
        AddKeyValueCommand.BatchItem item,
        SlimDataState state,
        KeyValueCommandResult result)
    {
        var keyValues = state.KeyValues;

        keyValues = keyValues.SetItem(item.Key, item.Value);
        
        var ttlKey = TtlKey(item.Key);
        if (item.ExpireAtUtcTicks.HasValue)
        {
            var bytes = BitConverter.GetBytes(item.ExpireAtUtcTicks.Value);
            keyValues = keyValues.SetItem(ttlKey, bytes);
        }
        else if (keyValues.ContainsKey(ttlKey)) {
            keyValues = keyValues.Remove(ttlKey);
        }

        state.KeyValues = keyValues;
        result.SetApplied(item.Value);
    }

    private static void DoIncrementInteger(
        AddKeyValueCommand.BatchItem item,
        SlimDataState state,
        KeyValueCommandResult result)
    {
        var keyValues = state.KeyValues;
        var current = 0L;

        if (TryGetActiveValue(ref keyValues, item.Key, item.NowTicks, out var existing) &&
            !TryParseInteger(existing, out current))
        {
            state.KeyValues = keyValues;
            result.SetError(KeyValueCommandStatus.InvalidNumber, "Value is not an integer.");
            return;
        }

        long next;
        try
        {
            next = checked(current + item.IntegerDelta);
        }
        catch (OverflowException)
        {
            state.KeyValues = keyValues;
            result.SetError(KeyValueCommandStatus.Overflow, "Integer increment overflow.");
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(next.ToString(CultureInfo.InvariantCulture));
        keyValues = keyValues.SetItem(item.Key, bytes);
        if (item.ExpireAtUtcTicks.HasValue)
        {
            var ttlBytes = BitConverter.GetBytes(item.ExpireAtUtcTicks.Value);
            keyValues = keyValues.SetItem(TtlKey(item.Key), ttlBytes);
        }
        state.KeyValues = keyValues;
        result.SetApplied(bytes, integerValue: next);
    }

    private static void DoIncrementFloat(
        AddKeyValueCommand.BatchItem item,
        SlimDataState state,
        KeyValueCommandResult result)
    {
        var keyValues = state.KeyValues;
        var current = 0m;

        if (TryGetActiveValue(ref keyValues, item.Key, item.NowTicks, out var existing) &&
            !TryParseDecimal(existing, out current))
        {
            state.KeyValues = keyValues;
            result.SetError(KeyValueCommandStatus.InvalidNumber, "Value is not a decimal number.");
            return;
        }

        decimal next;
        try
        {
            next = checked(current + item.FloatDelta);
        }
        catch (OverflowException)
        {
            state.KeyValues = keyValues;
            result.SetError(KeyValueCommandStatus.Overflow, "Decimal increment overflow.");
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(next.ToString("G29", CultureInfo.InvariantCulture));
        keyValues = keyValues.SetItem(item.Key, bytes);
        if (item.ExpireAtUtcTicks.HasValue)
        {
            var ttlBytes = BitConverter.GetBytes(item.ExpireAtUtcTicks.Value);
            keyValues = keyValues.SetItem(TtlKey(item.Key), ttlBytes);
        }
        state.KeyValues = keyValues;
        result.SetApplied(bytes, decimalValue: next);
    }

    private static void DoInvalidKeyValueOperation(KeyValueCommandResult result)
    {
        result.SetError(KeyValueCommandStatus.InvalidNumber, "Unsupported key/value operation.");
    }

    private static bool TryGetActiveValue(
        ref ImmutableDictionary<string, ReadOnlyMemory<byte>> keyValues,
        string key,
        long nowTicks,
        out ReadOnlyMemory<byte> value)
    {
        var effectiveNowTicks = nowTicks > 0 ? nowTicks : DateTime.UtcNow.Ticks;
        var ttlKey = TtlKey(key);
        if (keyValues.TryGetValue(ttlKey, out var ttlBytes) &&
            TryReadInt64(ttlBytes, out var expireAtTicks) &&
            expireAtTicks <= effectiveNowTicks)
        {
            keyValues = keyValues.Remove(key).Remove(ttlKey);
            value = default;
            return false;
        }

        return keyValues.TryGetValue(key, out value);
    }

    private static bool TryReadInt64(ReadOnlyMemory<byte> bytes, out long value)
    {
        value = 0;
        if (bytes.Length < sizeof(long))
            return false;

        value = BitConverter.ToInt64(bytes.Span);
        return true;
    }

    private static bool TryParseInteger(ReadOnlyMemory<byte> bytes, out long value)
    {
        value = 0;
        try
        {
            var text = StrictUtf8.GetString(bytes.Span);
            return !string.IsNullOrEmpty(text) &&
                   long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryParseDecimal(ReadOnlyMemory<byte> bytes, out decimal value)
    {
        value = 0;
        try
        {
            var text = StrictUtf8.GetString(bytes.Span);
            return !string.IsNullOrEmpty(text) &&
                   decimal.TryParse(
                       text,
                       NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                       CultureInfo.InvariantCulture,
                       out value);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static ValueTask DoDeleteKeyValueAsync(DeleteKeyValueCommand cmd, SlimDataState state)
    {
        var keyValues = state.KeyValues;
        
        if (keyValues.ContainsKey(cmd.Key)){
            keyValues = keyValues.Remove(cmd.Key);
        }
        var ttlKey = TtlKey(cmd.Key);
        if (keyValues.ContainsKey(ttlKey)){
            keyValues = keyValues.Remove(ttlKey);
        }
        state.KeyValues = keyValues;
        return default;
    }

    internal static ValueTask DoDeleteHashSetAsync(DeleteHashSetCommand cmd, SlimDataState state)
    {
        var key = cmd.Key;
        if (string.IsNullOrEmpty(key) || !state.Hashsets.ContainsKey(key))
            return default;
        
        if (string.IsNullOrEmpty(cmd.DictionaryKey))
        {
            state.Hashsets = state.Hashsets.Remove(key);
        }
        else
        {
            var dict = state.Hashsets[key];
            if (dict.ContainsKey(cmd.DictionaryKey))
                state.Hashsets = state.Hashsets.SetItem(key, dict.Remove(cmd.DictionaryKey));
        }

        return default;
    }

    internal static ValueTask DoExecuteBatchAsync(
        ExecuteBatchCommand command,
        SlimDataState state,
        object? context = null)
    {
        var envelope = SlimDataRaftBatchEnvelopeCodec.Deserialize(command.Payload.Span);

        var responses = new SlimDataCommandBatchResponse[envelope.Requests.Length];
        for (var i = 0; i < envelope.Requests.Length; i++)
            responses[i] = ApplyBatchRequest(envelope.Requests[i], state);

        if (context is SlimDataCommandBatchContext batchContext)
            batchContext.SetResponses(responses);

        return default;
    }

    /// <summary>
    /// The Do*Async handlers apply their command synchronously and return a completed ValueTask
    /// (they are also exposed to the DotNext command pipeline). The batch path consumes that
    /// ValueTask here instead of discarding it.
    /// </summary>
    private static void Apply(ValueTask completed) => completed.AsTask().GetAwaiter().GetResult();

    private static SlimDataCommandBatchResponse ApplyBatchRequest(
        SlimDataCommandBatchRequest request,
        SlimDataState state)
    {
        var sessionKey = SlimDataCommandBatchValidator.ProducerSessionKeyPrefix + request.ProducerId;
        if (state.KeyValues.TryGetValue(sessionKey, out var sessionBytes))
        {
            SlimDataProducerSessionView? session;
            try
            {
                session = SlimDataProducerSessionCodec.Deserialize(sessionBytes);
            }
            catch (Exception ex) when (ex is MemoryPackSerializationException || SlimDataCommandCodec.IsStructuralException(ex))
            {
                throw new InvalidDataException("The persisted SlimData producer session is invalid.", ex);
            }

            if (session is { } cachedSession)
            {
                if (string.Equals(cachedSession.GenerationId, request.GenerationId, StringComparison.Ordinal))
                {
                    if (cachedSession.Sequence == request.Sequence &&
                        string.Equals(cachedSession.RequestId, request.RequestId, StringComparison.Ordinal))
                    {
                        var duplicate = DeserializeCachedResponse(cachedSession.Response.Span);
                        duplicate.Duplicate = true;
                        return duplicate;
                    }

                    if (request.Sequence != cachedSession.Sequence + 1)
                        return CreateSequenceGapResponse(request, cachedSession.Sequence + 1);
                }
                else if (request.Sequence != 1)
                {
                    return CreateSequenceGapResponse(request, 1);
                }
            }
        }
        else if (request.Sequence != 1)
        {
            return CreateSequenceGapResponse(request, 1);
        }

        var results = new SlimDataBatchOperationResult[request.Operations.Length];
        for (var i = 0; i < request.Operations.Length;)
        {
            if (request.Operations[i].Kind == SlimDataBatchOperationKind.HttpAdmission)
            {
                i = HttpAdmissionStore.ApplyRun(request.Operations, i, results, state);
                continue;
            }
            if (request.Operations[i].Kind != SlimDataBatchOperationKind.ListLeftPush)
            {
                results[i] = ApplyBatchOperation(request.Operations[i], state);
                i++;
                continue;
            }

            var end = i + 1;
            while (end < request.Operations.Length &&
                   request.Operations[end].Kind == SlimDataBatchOperationKind.ListLeftPush)
            {
                end++;
            }

            List<ListLeftPushBatchCommand.BatchItem> items = [with(capacity: end - i)];
            for (var index = i; index < end; index++)
            {
                SlimDataBatchOperation operation = request.Operations[index];
                items.Add(new ListLeftPushBatchCommand.BatchItem
                {
                    Key = operation.Key,
                    Identifier = operation.ElementId,
                    NowTicks = operation.NowTicks,
                    RetryTimeout = operation.RetryTimeoutSeconds,
                    Retries = operation.Retries.ToList(),
                    HttpStatusCodesWorthRetrying = operation.HttpStatusRetries.ToList(),
                    Value = operation.Value
                });
                results[index] = new SlimDataBatchOperationResult
                {
                    Kind = operation.Kind,
                    RequestId = operation.RequestId,
                    Applied = true,
                    ElementId = operation.ElementId
                };
            }

            Apply(DoListLeftPushBatchAsync(new ListLeftPushBatchCommand { Items = items }, state));
            i = end;
        }

        var response = new SlimDataCommandBatchResponse
        {
            ProducerId = request.ProducerId,
            Sequence = request.Sequence,
            RequestId = request.RequestId,
            ExpectedSequence = request.Sequence + 1,
            Results = results
        };

        var responseBytes = SlimDataCommandBatchResponseCodec.Serialize(response);
        var producerSession = new SlimDataProducerSession
        {
            GenerationId = request.GenerationId,
            Sequence = request.Sequence,
            RequestId = request.RequestId,
            Response = responseBytes
        };
        state.KeyValues = state.KeyValues.SetItem(
            sessionKey,
            SlimDataProducerSessionCodec.Serialize(producerSession));

        return response;
    }

    private static SlimDataCommandBatchResponse DeserializeCachedResponse(ReadOnlySpan<byte> response)
    {
        try
        {
            return MemoryPackPayload.Deserialize<SlimDataCommandBatchResponse>(response)
                ?? throw new InvalidDataException("The cached SlimData producer response is null.");
        }
        catch (Exception ex) when (ex is MemoryPackSerializationException || SlimDataCommandCodec.IsStructuralException(ex))
        {
            throw new InvalidDataException("The cached SlimData producer response is invalid.", ex);
        }
    }

    private static SlimDataCommandBatchResponse CreateSequenceGapResponse(
        SlimDataCommandBatchRequest request,
        long expectedSequence)
        => new()
        {
            ProducerId = request.ProducerId,
            Sequence = request.Sequence,
            RequestId = request.RequestId,
            SequenceGap = true,
            ExpectedSequence = expectedSequence,
            ErrorMessage =
                $"Producer {request.ProducerId} sent sequence {request.Sequence}; expected {expectedSequence}.",
            Results = []
        };

    private static SlimDataBatchOperationResult ApplyBatchOperation(
        SlimDataBatchOperation operation,
        SlimDataState state)
    {
        var result = new SlimDataBatchOperationResult
        {
            Kind = operation.Kind,
            RequestId = operation.RequestId,
            Applied = true
        };

        switch (operation.Kind)
        {
            case SlimDataBatchOperationKind.FileAdmission:
                var admissionResult = FileAdmissionStore.Apply(
                    MemoryPackPayload.Deserialize<FileAdmissionMutation>(operation.Value)!, state, operation.NowTicks);
                result.KeyValueResult = new KeyValueCommandResult
                {
                    Status = admissionResult.Applied ? KeyValueCommandStatus.Applied : KeyValueCommandStatus.NotCommitted,
                    Value = MemoryPackPayload.Serialize(admissionResult),
                    ErrorMessage = admissionResult.Error
                };
                result.Applied = admissionResult.Applied;
                result.ErrorMessage = admissionResult.Error;
                break;
            case SlimDataBatchOperationKind.WebSocketDirectory:
                result.WebSocketDirectoryResult = WebSocketDirectoryStore.Apply(
                    MemoryPackPayload.Deserialize<WebSocketDirectoryMutation>(operation.Value)!, state);
                break;
            case SlimDataBatchOperationKind.Stream:
                result.StreamResult = DurableStreamStore.Apply(
                    MemoryPackPayload.Deserialize<DurableStreamMutation>(operation.Value)!, state);
                break;
            case SlimDataBatchOperationKind.DeadLetter:
                result.DeadLetterResult = DeadLetterStateMachine.Apply(
                    MemoryPackPayload.Deserialize<DeadLetterMutation>(operation.Value)!, state);
                break;
            case SlimDataBatchOperationKind.KeyValue:
            {
                var keyValueResult = new KeyValueCommandResult();
                Apply(DoAddKeyValueAsync(
                    new AddKeyValueCommand
                    {
                        Items =
                        [
                            new AddKeyValueCommand.BatchItem
                            {
                                Operation = operation.KeyValueOperation,
                                Key = operation.Key,
                                Value = operation.Value,
                                IntegerDelta = operation.IntegerDelta,
                                FloatDelta = operation.FloatDelta,
                                ExpireAtUtcTicks = operation.ExpireAtUtcTicks,
                                NowTicks = operation.NowTicks
                            }
                        ]
                    },
                    state,
                    keyValueResult));
                result.KeyValueResult = keyValueResult;
                result.Applied = keyValueResult.Applied;
                result.ErrorMessage = keyValueResult.ErrorMessage;
                break;
            }

            case SlimDataBatchOperationKind.DeleteKeyValue:
                Apply(DoDeleteKeyValueAsync(new DeleteKeyValueCommand { Key = operation.Key }, state));
                break;

            case SlimDataBatchOperationKind.AddHashSet:
                Apply(DoAddHashSetAsync(
                    new AddHashSetCommand
                    {
                        Key = operation.Key,
                        Value = operation.HashValues!
                            .ToDictionary(
                                static item => item.Key,
                                static item => (ReadOnlyMemory<byte>)item.Value),
                        ExpireAtUtcTicks = operation.ExpireAtUtcTicks
                    },
                    state));
                break;

            case SlimDataBatchOperationKind.DeleteHashSet:
                Apply(DoDeleteHashSetAsync(
                    new DeleteHashSetCommand
                    {
                        Key = operation.Key,
                        DictionaryKey = operation.DictionaryKey
                    },
                    state));
                break;

            case SlimDataBatchOperationKind.ListLeftPush:
                Apply(DoListLeftPushBatchAsync(
                    new ListLeftPushBatchCommand
                    {
                        Items =
                        [
                            new ListLeftPushBatchCommand.BatchItem
                            {
                                Key = operation.Key,
                                Identifier = operation.ElementId,
                                NowTicks = operation.NowTicks,
                                RetryTimeout = operation.RetryTimeoutSeconds,
                                Retries = operation.Retries.ToList(),
                                HttpStatusCodesWorthRetrying = operation.HttpStatusRetries.ToList(),
                                Value = operation.Value
                            }
                        ]
                    },
                    state));
                result.ElementId = operation.ElementId;
                break;

            case SlimDataBatchOperationKind.ListRightPop:
                Pop(operation, state, result);
                break;

            case SlimDataBatchOperationKind.ListCallback:
                Apply(DoListCallbackAsync(
                    new ListCallbackCommand
                    {
                        Key = operation.Key,
                        NowTicks = operation.NowTicks,
                        CallbackElements = operation.CallbackItems.AsValueEnumerable()
                            .Select(static item => new CallbackElement(item.Id, item.HttpCode))
                            .ToList()
                    },
                    state));
                break;

            default:
                throw new InvalidDataException($"Unsupported SlimData operation kind {(byte)operation.Kind}.");
        }

        return result;
    }

    internal static void Pop(SlimDataBatchOperation operation, SlimDataState state, SlimDataBatchOperationResult result,
        HttpBudget? strictBudget = null)
    {
        Apply(DoListRightPopAsync(
            new ListRightPopCommand
            {
                Key = operation.Key,
                Count = operation.Count,
                NowTicks = operation.NowTicks,
                IdTransaction = operation.TransactionId,
                ReservedIps = operation.ReservedIps.ToList()
            },
            state, strictBudget));
        result.QueueItems = GetPoppedQueueItems(operation, state);
    }

    private static QueueData[] GetPoppedQueueItems(
        SlimDataBatchOperation operation,
        SlimDataState state)
    {
        return state.Queue(operation.Key).Active.AsValueEnumerable()
            .Where(item =>
                item.IsRunning(operation.NowTicks) &&
                item.RetryQueueElements[^1].IdTransaction == operation.TransactionId)
            .Select(static item => new QueueData(
                item.Id,
                GetQueueValueBuffer(item.Value),
                item.GetTryNumber(),
                item.IsLastTry(),
                item.GetLastRetryTimeTicks(),
                item.GetHttpTimeoutTicks(),
                item.GetLastReservedIp()))
            .ToArray();
    }

    private static byte[] GetQueueValueBuffer(ReadOnlyMemory<byte> value)
    {
        if (MemoryMarshal.TryGetArray(value, out ArraySegment<byte> segment) &&
            segment.Offset == 0 &&
            segment.Count == segment.Array!.Length)
        {
            return segment.Array;
        }

        return value.ToArray();
    }

    public static CommandInterpreter InitInterpreter(SlimDataState state)
    {
        ValueTask ListRightPopHandler(ListRightPopCommand c, CancellationToken t) => DoListRightPopAsync(c, state);
        ValueTask ListLeftPushBatchHandler(ListLeftPushBatchCommand c, CancellationToken t) => DoListLeftPushBatchAsync(c, state);
        ValueTask AddHashSetHandler(AddHashSetCommand c, CancellationToken t) => DoAddHashSetAsync(c, state);
        ValueTask DeleteHashSetHandler(DeleteHashSetCommand c, CancellationToken t) => DoDeleteHashSetAsync(c, state);
        ValueTask AddKeyValueHandler(AddKeyValueCommand c, object? context, CancellationToken t) =>
            DoAddKeyValueAsync(c, state, context);
        ValueTask DeleteKeyValueHandler(DeleteKeyValueCommand c, CancellationToken t) => DoDeleteKeyValueAsync(c, state);
        ValueTask ListSetQueueItemStatusAsync(ListCallbackCommand c, CancellationToken t) => DoListCallbackAsync(c, state);
        ValueTask ListCallbackBatchHandler(ListCallbackBatchCommand c, CancellationToken t) => DoListCallbackBatchAsync(c, state);
        ValueTask ExecuteBatchHandler(ExecuteBatchCommand c, object? context, CancellationToken t) =>
            DoExecuteBatchAsync(c, state, context);

        var interpreter = new CommandInterpreter.Builder()
            .Add(new Func<ListRightPopCommand, CancellationToken, ValueTask>(ListRightPopHandler))
            .Add(new Func<ListLeftPushBatchCommand, CancellationToken, ValueTask>(ListLeftPushBatchHandler))
            .Add(new Func<AddHashSetCommand, CancellationToken, ValueTask>(AddHashSetHandler))
            .Add(new Func<DeleteHashSetCommand, CancellationToken, ValueTask>(DeleteHashSetHandler))
            .Add(new Func<AddKeyValueCommand, object?, CancellationToken, ValueTask>(AddKeyValueHandler))
            .Add(new Func<DeleteKeyValueCommand, CancellationToken, ValueTask>(DeleteKeyValueHandler))
            .Add(new Func<ListCallbackCommand, CancellationToken, ValueTask>(ListSetQueueItemStatusAsync))
            .Add(new Func<ListCallbackBatchCommand, CancellationToken, ValueTask>(ListCallbackBatchHandler))
            .Add(new Func<ExecuteBatchCommand, object?, CancellationToken, ValueTask>(ExecuteBatchHandler))
            .Build();

        return interpreter;
    }
}
#pragma warning restore CA2252
