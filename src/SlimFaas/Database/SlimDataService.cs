using MemoryPack;
using ZLinq;
using System.Buffers;
using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using System.IO.Hashing;
using System.Net;
using System.Text;
using DotNext;
using DotNext.Net.Cluster;
using DotNext.Net.Cluster.Consensus.Raft;
using Microsoft.Extensions.Options;
using SlimData;
using SlimData.Commands;
using SlimFaas.Options;

namespace SlimFaas.Database;

#pragma warning disable CA2252 // DotNext preview APIs (IAsyncBinaryReader, static abstract members)
public sealed class SlimDataService : IDatabaseService, IActivityReader, IAsyncDisposable
{
    private const string UnifiedBatchKind = "commands";
    private const string UnifiedBatchResource = "SlimData/CommandBatch";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReadBarrierTimeout = TimeSpan.FromSeconds(5);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServiceProvider _serviceProvider;
    private readonly IRaftCluster _cluster;
    private readonly ISlimDataProtocolCompatibility _protocolCompatibility;
    private readonly ILogger<SlimDataService> _logger;
    private readonly TimeSpan _timeMaxToWaitForLeader = TimeSpan.FromMilliseconds(3000);
    private readonly BatchPartition[] _batchPartitions;
    private readonly SlimDataBatchMode _batchMode;
    private readonly bool _lowLoadFastPathEnabled;
    private readonly bool _queueLowLatencyEnabled;
    private readonly TimeSpan _queueMutationMaxWait;
    private readonly SlimDataBatchLoadController _loadController;
    private readonly SlimDataBatchCapacityLimiter? _partitionCapacityLimiter;
    private readonly string _generationId = Guid.NewGuid().ToString("N");
    private readonly Lock _leaderEpochLock = new();
    private CancellationTokenSource? _leaderEpoch = new();

    // Delays (in seconds) shared by every read-path Retry.DoAsync so that no
    // array is allocated per call.
    private static readonly int[] RetryDelays = [1, 1, 1];

    // Client reused for every batch flush (up to one flush every ~3-5 ms in
    // low-latency mode) instead of a CreateClient/Dispose per flush. Same pattern
    // as SendClient: its SocketsHttpHandler bounds pooled connection age while
    // leader failover still selects the URI independently for each request.
    private HttpClient? _batchHttpClient;

    public const string HttpClientName = "SlimDataHttpClient";

    public SlimDataService(
        IHttpClientFactory httpClientFactory,
        IServiceProvider serviceProvider,
        IRaftCluster cluster,
        ISlimDataProtocolCompatibility protocolCompatibility,
        SlimDataInfo slimDataInfo,
        IOptions<SlimDataOptions> slimDataOptions,
        ILogger<SlimDataService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _serviceProvider = serviceProvider;
        _cluster = cluster;
        _protocolCompatibility = protocolCompatibility;
        _logger = logger;
        var options = slimDataOptions.Value;
        _batchMode = options.BatchMode;
        _lowLoadFastPathEnabled = options.LowLoadFastPath;
        _queueLowLatencyEnabled = options.QueueLowLatencyEnabled;
        _queueMutationMaxWait = TimeSpan.FromMilliseconds(options.QueueMutationMaxWaitMilliseconds);
        _loadController = new SlimDataBatchLoadController(options.LowLoadRequestsPerSecond);

        var partitionCount = _batchMode == SlimDataBatchMode.PartitionedByKey
            ? options.BatchPartitionCount
            : 1;
        if (partitionCount > 1)
            _partitionCapacityLimiter = new SlimDataBatchCapacityLimiter(4096, 64L * 1024 * 1024);

        var baseProducerId = $"{Environment.MachineName}:{slimDataInfo.Port}";
        _batchPartitions = new BatchPartition[partitionCount];
        for (var index = 0; index < partitionCount; index++)
        {
            var kind = partitionCount == 1
                ? UnifiedBatchKind
                : $"{UnifiedBatchKind}-p{index:D2}";
            var producerId = partitionCount == 1
                ? baseProducerId
                : $"{baseProducerId}:partition:{index}";
#pragma warning disable CA2000 // owned by the BatchPartition, disposed with the service
            var batcher = new MultiRateAdaptiveBatcher(
                idleStop: TimeSpan.FromSeconds(15),
                maxWaitPerTick: TimeSpan.FromSeconds(5),
                logger: _logger);
#pragma warning restore CA2000
            var partition = new BatchPartition(kind, producerId, batcher);
            _batchPartitions[index] = partition;
            batcher.RegisterKind<SlimDataBatchOperation, SlimDataBatchOperationResult>(
                kind: kind,
                batchHandler: (batch, cancellationToken) =>
                    BatchMutationHandlerAsync(partition, batch, cancellationToken),
                tiers:
                [
                    new RateTier(0, TimeSpan.FromMilliseconds(225)),
                    new RateTier(4_000, TimeSpan.FromMilliseconds(100)),
                ],
                maxBatchSize: 512,
                maxQueueLength: partitionCount == 1 ? 4096 : 0,
                maxQueueBytes: partitionCount == 1 ? 64L * 1024 * 1024 : 0L,
                maxBatchBytes: 15 * 1024 * 1024,
                sizeEstimatorBytes: EstimateOperationBytes,
                coalesceWindow: TimeSpan.FromMilliseconds(3),
                timingProvider: _lowLoadFastPathEnabled ? _loadController.GetTiming : null);
        }
        _cluster.LeaderChanged += OnLeaderChanged;
    }

    // SlimPersistentState is a singleton: cache the resolution instead of querying
    // the DI container on every read. Resolution stays lazy (not in the constructor)
    // to preserve the startup initialization order; the potential race is benign,
    // both threads get the same instance.
    private ISupplier<SlimDataPayload>? _persistentState;

    private ISupplier<SlimDataPayload> SimplePersistentState =>
        _persistentState ??= _serviceProvider.GetRequiredService<SlimPersistentState>();

    public IReadOnlyList<AdaptiveBatchQueueStatistics> BatchQueueStatistics
        => _batchPartitions.AsValueEnumerable()
            .SelectMany(static partition => partition.Batcher.GetQueueStatistics())
            .ToArray();

    public SlimDataBatchMode BatchMode => _batchMode;

    public int BatchPartitionCount => _batchPartitions.Length;

    public bool LowLoadFastPathEnabled => _lowLoadFastPathEnabled;

    public bool QueueLowLatencyEnabled => _queueLowLatencyEnabled;

    public TimeSpan QueueMutationMaxWait => _queueMutationMaxWait;

    internal SlimDataBatchLoadSnapshot BatchLoadSnapshot
    {
        get
        {
            var snapshot = _loadController.GetSnapshot();
            if (_lowLoadFastPathEnabled)
                return snapshot;

            return snapshot with
            {
                Timing = new AdaptiveBatchTiming(
                    snapshot.Level == SlimDataBatchLoadLevel.High
                        ? TimeSpan.FromMilliseconds(100)
                        : TimeSpan.FromMilliseconds(225),
                    TimeSpan.FromMilliseconds(3))
            };
        }
    }

    private static long? ToExpireAtUtcTicks(long? ttlMs)
    {
        if (!ttlMs.HasValue)
            return null;

        var now = DateTime.UtcNow.Ticks;
        if (ttlMs.Value <= 0)
            return now;

        try
        {
            return checked(now + checked(ttlMs.Value * TimeSpan.TicksPerMillisecond));
        }
        catch (OverflowException)
        {
            return long.MaxValue;
        }
    }

    private static string TtlKey(string key) => key + SlimDataInterpreter.TimeToLivePostfix;

    private static int EstimateOperationBytes(SlimDataBatchOperation operation)
    {
        long result = 256L +
                      Encoding.UTF8.GetByteCount(operation.Key ?? string.Empty) +
                      Encoding.UTF8.GetByteCount(operation.RequestId ?? string.Empty) +
                      (operation.Value?.Length ?? 0);
        if (operation.HashValues is not null)
        {
            foreach (var (field, value) in operation.HashValues)
                result += Encoding.UTF8.GetByteCount(field) + (value?.Length ?? 0) + 16L;
        }

        result += (operation.Retries?.Length ?? 0) * sizeof(int);
        result += (operation.HttpStatusRetries?.Length ?? 0) * sizeof(int);
        result += (operation.ReservedIps?.Sum(Encoding.UTF8.GetByteCount) ?? 0);
        result += (operation.CallbackItems?.Length ?? 0) * 64L;
        return checked((int)Math.Min(int.MaxValue, result));
    }

    private static SlimDataBatchOperation NewOperation(
        SlimDataBatchOperationKind kind,
        string key)
        => new()
        {
            Kind = kind,
            RequestId = Guid.NewGuid().ToString("N"),
            Key = key,
            NowTicks = DateTime.UtcNow.Ticks
        };

    public async Task DeleteAsync(string key)
    {
        _ = await EnqueueMutationAsync(
                NewOperation(SlimDataBatchOperationKind.DeleteKeyValue, key))
            .ConfigureAwait(false);
    }

    public Task<byte[]?> GetAsync(string key) =>
        Retry.DoAsync(() => DoGetAsync(key), _logger, RetryDelays);

    public async Task<KeyValueCommandResult> SetAsync(
        string key,
        byte[]? value = null,
        long? timeToLiveMilliseconds = null,
        KeyValueOperation operation = KeyValueOperation.Set,
        long integerDelta = 0,
        decimal floatDelta = 0)
    {
        var mutation = NewOperation(SlimDataBatchOperationKind.KeyValue, key);
        mutation.Value = value ?? [];
        mutation.ExpireAtUtcTicks = ToExpireAtUtcTicks(timeToLiveMilliseconds);
        mutation.KeyValueOperation = operation;
        mutation.IntegerDelta = integerDelta;
        mutation.FloatDelta = floatDelta;

        var response = await EnqueueMutationAsync(mutation).ConfigureAwait(false);
        return response.KeyValueResult
               ?? throw new DataException("The unified SlimData batch did not return a key/value result.");
    }

    public async Task<KeyValueCommandResult> SetQueueMetadataAsync(string key, byte[] value)
    {
        var mutation = NewOperation(SlimDataBatchOperationKind.KeyValue, key);
        mutation.Value = value;
        var response = await EnqueueMutationAsync(mutation, latencySensitive: true).ConfigureAwait(false);
        return response.KeyValueResult
               ?? throw new DataException("The unified SlimData batch did not return a key/value result.");
    }

    public async Task HashSetAsync(
        string key,
        IDictionary<string, byte[]> values,
        long? timeToLiveMilliseconds = null)
    {
        var mutation = NewOperation(SlimDataBatchOperationKind.AddHashSet, key);
        mutation.HashValues = new Dictionary<string, byte[]>(values);
        mutation.ExpireAtUtcTicks = ToExpireAtUtcTicks(timeToLiveMilliseconds);
        _ = await EnqueueMutationAsync(mutation).ConfigureAwait(false);
    }

    public async Task HashSetDeleteAsync(string key, string dictionaryKey = "")
    {
        var mutation = NewOperation(SlimDataBatchOperationKind.DeleteHashSet, key);
        mutation.DictionaryKey = dictionaryKey;
        _ = await EnqueueMutationAsync(mutation).ConfigureAwait(false);
    }

    public Task<IDictionary<string, byte[]>> HashGetAllAsync(string key) =>
        Retry.DoAsync(() => DoHashGetAllAsync(key), _logger, RetryDelays);

    public async Task<string> ListLeftPushAsync(
        string key,
        byte[] field,
        RetryInformation retryInformation,
        string? newElementId = null)
    {
        var mutation = NewOperation(SlimDataBatchOperationKind.ListLeftPush, key);
        mutation.Value = field;
        mutation.ElementId = string.IsNullOrWhiteSpace(newElementId)
            ? Guid.NewGuid().ToString()
            : newElementId;
        mutation.RetryTimeoutSeconds = retryInformation.RetryTimeoutSeconds;
        mutation.Retries = retryInformation.Retries?.ToArray() ?? [];
        mutation.HttpStatusRetries = retryInformation.HttpStatusRetries?.ToArray() ?? [];

        var response = await EnqueueMutationAsync(mutation, latencySensitive: true).ConfigureAwait(false);
        return response.ElementId
               ?? throw new DataException("The unified SlimData batch did not return a queue element ID.");
    }

    public async Task<IList<QueueData>?> ListRightPopAsync(
        string key,
        string transactionId,
        int count = 1,
        IList<string>? reservedIps = null)
    {
        var mutation = NewOperation(SlimDataBatchOperationKind.ListRightPop, key);
        mutation.TransactionId = transactionId;
        mutation.Count = count;
        mutation.ReservedIps = reservedIps?.ToArray() ?? [];
        var response = await EnqueueMutationAsync(mutation, latencySensitive: true).ConfigureAwait(false);
        return response.QueueItems?.ToList() ?? [];
    }

    public Task<IList<QueueData>> ListCountElementAsync(
        string key,
        IList<CountType> countTypes,
        int maximum = int.MaxValue) =>
        Retry.DoAsync(
            () => DoListCountElementAsync(key, countTypes, maximum),
            _logger,
            RetryDelays);

    public Task<long> ListCountAsync(
        string key,
        IList<CountType> countTypes,
        int maximum = int.MaxValue) =>
        Retry.DoAsync(
            () => DoListCountAsync(key, countTypes, maximum),
            _logger,
            RetryDelays);

    public Task<QueueDispatchState> GetQueueDispatchStateAsync(string key) =>
        Retry.DoAsync(() => DoGetQueueDispatchStateAsync(key), _logger, RetryDelays);

    public async Task ListCallbackAsync(
        string key,
        ListQueueItemStatus queueItemStatus)
    {
        var mutation = NewOperation(SlimDataBatchOperationKind.ListCallback, key);
        mutation.CallbackItems = queueItemStatus.Items?.ToArray() ?? [];
        _ = await EnqueueMutationAsync(mutation, latencySensitive: true).ConfigureAwait(false);
    }

    public Task<SlimDataBatchOperationResult> ExecuteHttpAdmissionAsync(HttpAdmissionMutation mutation)
    {
        var operation = NewOperation(SlimDataBatchOperationKind.HttpAdmission, "Queue:" + mutation.Function);
        operation.Value = MemoryPackPayload.Serialize(mutation);
        return EnqueueMutationAsync(operation, latencySensitive: true);
    }

    public async Task<FileAdmissionResult> ExecuteFileAdmissionAsync(FileAdmissionMutation mutation)
    {
        var operation = NewOperation(SlimDataBatchOperationKind.FileAdmission, FileAdmissionStore.IndexKey);
        _logger.LogFileAdmissionQueueMap(operation.RequestId, mutation.ElementId, mutation.FileId, mutation.Action);
        operation.Value = MemoryPackExactSerializer.Serialize(mutation);
        var response = await EnqueueMutationAsync(operation, latencySensitive: true).ConfigureAwait(false);
        return response.KeyValueResult?.Value is { } value
            ? MemoryPackPayload.Deserialize<FileAdmissionResult>(value)
                ?? throw new DataException("Missing file admission result.")
            : throw new DataException("Missing file admission result.");
    }

    public async Task<WebSocketDirectoryResult> ExecuteWebSocketDirectoryAsync(WebSocketDirectoryMutation mutation)
    {
        var operation = NewOperation(SlimDataBatchOperationKind.WebSocketDirectory, WebSocketDirectoryStore.Key);
        operation.Value = WebSocketDirectoryStore.SerializeMutation(mutation);
        var response = await EnqueueMutationAsync(operation, latencySensitive: true).ConfigureAwait(false);
        return response.WebSocketDirectoryResult ?? throw new DataException("Missing WebSocket directory result.");
    }

    public async Task<DurableStreamMutationResult> ExecuteStreamAsync(DurableStreamMutation mutation)
    {
        var operation = NewOperation(SlimDataBatchOperationKind.Stream, DurableStreamStore.DefinitionPrefix + mutation.Stream);
        operation.Value = MemoryPackExactSerializer.Serialize(mutation);
        var response = await EnqueueMutationAsync(operation, latencySensitive: true).ConfigureAwait(false);
        return response.StreamResult ?? throw new DataException("Missing durable Stream result.");
    }

    public async Task<DeadLetterMutationResult> ExecuteDeadLetterAsync(DeadLetterMutation mutation)
    {
        var operation = NewOperation(SlimDataBatchOperationKind.DeadLetter, "Queue:" + mutation.Function);
        operation.Value = MemoryPackExactSerializer.Serialize(mutation);
        var response = await EnqueueMutationAsync(operation, latencySensitive: true).ConfigureAwait(false);
        return response.DeadLetterResult ?? throw new DataException("Missing durable DLQ result.");
    }

    private async Task<SlimDataBatchOperationResult> EnqueueMutationAsync(
        SlimDataBatchOperation operation,
        bool latencySensitive = false)
    {
        bool isolatedPush = _loadController.RecordArrival(
            _lowLoadFastPathEnabled && operation.Kind == SlimDataBatchOperationKind.ListLeftPush);
        var partition = _batchPartitions.Length == 1
            ? _batchPartitions[0]
            : _batchPartitions[GetPartitionIndex(operation.Key, _batchPartitions.Length)];
        var operationBytes = EstimateOperationBytes(operation);
        _partitionCapacityLimiter?.Reserve(partition.Kind, operationBytes);
        try
        {
            return await partition.Batcher
                .EnqueueAsync<SlimDataBatchOperation, SlimDataBatchOperationResult>(
                    partition.Kind,
                    operation,
                    enqueueOptions: latencySensitive && _queueLowLatencyEnabled
                        ? new AdaptiveBatchEnqueueOptions(isolatedPush ? TimeSpan.Zero : _queueMutationMaxWait)
                        : default,
                    cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            _partitionCapacityLimiter?.Release(operationBytes);
        }
    }

    private async Task<IReadOnlyList<SlimDataBatchOperationResult>> BatchMutationHandlerAsync(
        BatchPartition partition,
        IReadOnlyList<SlimDataBatchOperation> batch,
        CancellationToken cancellationToken)
    {
        var sequence = partition.LastSuccessfulSequence + 1;
        var request = new SlimDataCommandBatchRequest
        {
            ProducerId = partition.ProducerId,
            GenerationId = _generationId,
            Sequence = sequence,
            RequestId = Guid.NewGuid().ToString("N"),
            Operations = batch.ToArray()
        };
        // Generated dispatch bypasses partially published root formatters;
        // exact sizing also avoids a second payload-sized temporary buffer.
        var payload = MemoryPackExactSerializer.Serialize(request);
        var attempt = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (_logger.IsEnabled(LogLevel.Trace))
                    TraceQueueOperations(request, null, "send-attempt", attempt + 1);
                var response = await SendCommandBatchAsync(payload, cancellationToken)
                    .ConfigureAwait(false);
                if (response.SequenceGap)
                {
                    throw new InvalidDataException(
                        response.ErrorMessage ??
                        $"SlimData producer sequence gap: expected {response.ExpectedSequence}.");
                }
                if (response.Sequence != sequence ||
                    !string.Equals(response.RequestId, request.RequestId, StringComparison.Ordinal) ||
                    response.Results.Length != batch.Count)
                {
                    throw new InvalidDataException("The unified SlimData batch response does not match its request.");
                }

                for (var i = 0; i < batch.Count; i++)
                {
                    if (!string.Equals(
                            response.Results[i].RequestId,
                            batch[i].RequestId,
                            StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            "The unified SlimData operation response order does not match its request.");
                    }
                }

                if (_logger.IsEnabled(LogLevel.Trace))
                    TraceQueueOperations(request, response, "response-validated", attempt + 1);
                partition.LastSuccessfulSequence = sequence;
                return response.Results;
            }
            catch (Exception ex) when (IsRetryableBatchFailure(ex, cancellationToken))
            {
                attempt++;
                _logger.LogRetryingTheSameOrderedSlimDataBatch(ex, partition.ProducerId, sequence, attempt);
                await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void TraceQueueOperations(SlimDataCommandBatchRequest request,
        SlimDataCommandBatchResponse? response, string stage, int attempt)
    {
        if (!_logger.IsEnabled(LogLevel.Trace))
            return;
        for (int index = 0; index < request.Operations.Length; index++)
        {
            SlimDataBatchOperation operation = request.Operations[index];
            if (operation.Kind is not (SlimDataBatchOperationKind.ListLeftPush or
                SlimDataBatchOperationKind.ListRightPop or SlimDataBatchOperationKind.ListCallback or
                SlimDataBatchOperationKind.FileAdmission))
                continue;
            SlimDataBatchOperationResult? result = response?.Results[index];
            if (operation.Kind == SlimDataBatchOperationKind.ListCallback)
            {
                foreach (QueueItemStatus item in operation.CallbackItems)
                    TraceElement(item.Id, item.HttpCode);
            }
            else
            {
                TraceElement(operation.ElementId, null);
            }
            if (result?.QueueItems is { } reservations)
            {
                foreach (QueueData item in reservations)
                    _logger.LogQueueReservationResult(operation.RequestId, item.Id, item.TryNumber, item.ReservedIp,
                        item.LastRetryTimeTicks, item.HttpTimeoutTicks);
            }

            void TraceElement(string elementId, int? statusCode) =>
                _logger.LogQueueOperationStage(stage, request.ProducerId, request.GenerationId, request.Sequence,
                    request.RequestId, operation.RequestId, operation.Kind, operation.Key, elementId, statusCode,
                    attempt, result?.Applied, response?.Duplicate);
        }
    }

    private async Task<SlimDataCommandBatchResponse> SendCommandBatchAsync(
        byte[] payload,
        CancellationToken cancellationToken)
    {
        // A leader URI belongs to the observed leader and consensus epochs. Cancel a stale
        // in-flight request when either epoch ends instead of holding the ordered
        // producer until HttpClient.Timeout. The caller retries the same batch
        // identity, including when the previous leader already committed it.
        using var consensusCancellation = CreateLeaderRequestCancellation(cancellationToken);
        CancellationToken requestToken = consensusCancellation.Token;
        var endpoint = await GetAndWaitForLeader(requestToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri($"{endpoint}{UnifiedBatchResource}"))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new ByteArrayContent(payload)
        };
        HttpClient httpClient = _batchHttpClient ??= _httpClientFactory.CreateClient(HttpClientName);
        // Headers-only completion avoids HttpClient's full-body buffer followed
        // by ReadAsByteArrayAsync's second large copy. Keep the configured timeout
        // over the whole exchange, including the body, as well as both epochs.
        consensusCancellation.CancelAfter(httpClient.Timeout);
        using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                requestToken)
            .ConfigureAwait(false);

        byte[] bytes = await ReadCommandBatchBodyAsync(httpClient, response, requestToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new InvalidDataException(
                bytes.Length == 0
                    ? "The unified SlimData endpoint rejected the command batch."
                    : Encoding.UTF8.GetString(bytes));
        }

        if (response.StatusCode == HttpStatusCode.Conflict && bytes.Length > 0)
        {
            return MemoryPackPayload.Deserialize<SlimDataCommandBatchResponse>(bytes)
                   ?? throw new DataException("The unified SlimData endpoint returned an empty conflict response.");
        }

        ThrowIfSlimDataUnavailable(response);
        if (!response.IsSuccessStatusCode)
            throw new DataException($"The unified SlimData endpoint returned HTTP {(int)response.StatusCode}.");

        return MemoryPackPayload.Deserialize<SlimDataCommandBatchResponse>(bytes)
               ?? throw new DataException("The unified SlimData endpoint returned a null response.");
    }

    private static async Task<byte[]> ReadCommandBatchBodyAsync(
        HttpClient client, HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength is not { } length)
        {
            // Preserve the configured buffer limit for older or chunked peers.
            await response.Content.LoadIntoBufferAsync(client.MaxResponseContentBufferSize, token).ConfigureAwait(false);
            return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        }

        if (length > client.MaxResponseContentBufferSize || length > Array.MaxLength)
            throw new HttpRequestException("The unified SlimData response exceeds the configured buffer limit.");

        byte[] bytes = GC.AllocateUninitializedArray<byte>(checked((int)length));
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    private CancellationTokenSource CreateLeaderRequestCancellation(CancellationToken cancellationToken)
    {
        using (_leaderEpochLock.EnterScope())
        {
            ObjectDisposedException.ThrowIf(_leaderEpoch is null, this);
            return CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _cluster.ConsensusToken, _leaderEpoch.Token);
        }
    }

    private void OnLeaderChanged(ICluster cluster, IClusterMember? leader)
    {
        CancellationTokenSource previous;
        using (_leaderEpochLock.EnterScope())
        {
            if (_leaderEpoch is null)
                return;
            previous = _leaderEpoch;
            _leaderEpoch = new CancellationTokenSource();
        }
        try { previous.Cancel(); }
        finally { previous.Dispose(); }
    }

    private static bool IsRetryableBatchFailure(
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return false;
        return exception is not InvalidDataException and
            not BatchItemTooLargeException and
            not BatchQueueFullException;
    }

    async Task<long[]> IActivityReader.ReadActivityAsync(IReadOnlyList<string> functions, CancellationToken token)
    {
        if (functions.Count == 0) return [];
        long started = Stopwatch.GetTimestamp();
        await WaitForReadBarrierAsync(token).ConfigureAwait(false);
        ActivityTelemetry.Barrier.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        var data = SimplePersistentState.Invoke();
        long now = DateTime.UtcNow.Ticks;
        var ticks = new long[functions.Count];
        for (int i = 0; i < ticks.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            ticks[i] = ActivityTick(data, functions[i], now);
        }
        ActivityTelemetry.Keys.Add(ticks.Length);
        return ticks;
    }

    internal static long ActivityTick(in SlimDataPayload data, string function, long now)
    {
        string key = "TicksLastCall:" + function;
        return data.KeyValues.TryGetValue(key, out var value) &&
            (!TryReadExpireAtFromKeyValues(data, key, out long expiry) || expiry > now)
            ? MemoryPackSerializer.Deserialize<long>(value.Span) : 0;
    }

    private async Task WaitForReadBarrierAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ReadBarrierTimeout);
        try
        {
            await GetAndWaitForLeader(timeout.Token).ConfigureAwait(false);

            // On a follower, the read barrier asks the leader for its current
            // commit index and waits until that index is applied locally.
            // Weak avoids forcing unrelated pending writes on the leader; a
            // completed SetAsync is already committed before it returns.
            await _cluster.ApplyReadBarrierAsync(ReadBarrierType.Weak, timeout.Token)
                .ConfigureAwait(false);
            // DotNext's weak leader fast path can return once its write barrier
            // is committed, while the local state-machine applier is behind.
            // Do not capture local values until the visible commit is applied.
            var log = _cluster.AuditTrail;
            await log.WaitForApplyAsync(log.LastCommittedEntryIndex, timeout.Token)
                .ConfigureAwait(false);
            await MasterWaitForLeaseToken(timeout.Token).ConfigureAwait(false);
        }
        catch (QuorumUnreachableException ex)
        {
            throw new SlimDataUnavailableException(
                "Raft quorum is unavailable for a linearizable read.", ex);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new SlimDataUnavailableException(
                "Raft read barrier or leader lease timed out.", ex);
        }
    }

    private async Task<byte[]?> DoGetAsync(string key)
    {
        await WaitForReadBarrierAsync(CancellationToken.None).ConfigureAwait(false);
        var data = SimplePersistentState.Invoke();
        if (TryReadExpireAtFromKeyValues(data, key, out var expireAt) &&
            expireAt <= DateTime.UtcNow.Ticks)
        {
            return null;
        }

        return data.KeyValues.TryGetValue(key, out var value)
            ? value.ToArray()
            : null;
    }

    private async Task<IDictionary<string, byte[]>> DoHashGetAllAsync(string key)
    {
        await WaitForReadBarrierAsync(CancellationToken.None).ConfigureAwait(false);

        var data = SimplePersistentState.Invoke();
        if (TryReadExpireAtFromHashsets(data, key, out var expireAt) &&
            expireAt <= DateTime.UtcNow.Ticks)
        {
            await HashSetDeleteAsync(key).ConfigureAwait(false);
            return new Dictionary<string, byte[]>(0);
        }

        var dictionary = data.Hashsets.TryGetValue(key, out var value)
            ? value
            : ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty;
        var result = new Dictionary<string, byte[]>(dictionary.Count);
        foreach (var (field, bytes) in dictionary)
        {
            if (!string.Equals(field, SlimDataInterpreter.HashsetTtlField, StringComparison.Ordinal))
                result.Add(field, bytes.ToArray());
        }
        return result;
    }

    private async Task<IList<QueueData>> DoListCountElementAsync(
        string key,
        IList<CountType> countTypes,
        int maximum)
    {
        await GetAndWaitForLeader(CancellationToken.None).ConfigureAwait(false);
        await WaitForLocalApplyAsync(CancellationToken.None).ConfigureAwait(false);

        var data = SimplePersistentState.Invoke();
        var value = data.Queue(key).Items.ToImmutableArray();
        if (value.IsDefaultOrEmpty ||
            countTypes.Count == 0)
        {
            return [];
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        var result = new List<QueueElement>();
        if (countTypes.Contains(CountType.Available))
            result.AddRange(value.GetQueueAvailableElement(nowTicks, maximum));
        if (countTypes.Contains(CountType.Running))
            result.AddRange(value.GetQueueRunningElement(nowTicks));
        if (countTypes.Contains(CountType.WaitingForRetry))
            result.AddRange(value.GetQueueWaitingForRetryElement(nowTicks));

        return result.AsValueEnumerable()
            .Select(static item => new QueueData(
                item.Id,
                item.Value.ToArray(),
                item.GetTryNumber(),
                item.IsLastTry(),
                item.GetLastRetryTimeTicks(),
                item.GetHttpTimeoutTicks(),
                item.GetLastReservedIp()))
            .ToList();
    }

    private async Task<long> DoListCountAsync(
        string key,
        IList<CountType> countTypes,
        int maximum)
    {
        await GetAndWaitForLeader(CancellationToken.None).ConfigureAwait(false);
        await WaitForLocalApplyAsync(CancellationToken.None).ConfigureAwait(false);

        var data = SimplePersistentState.Invoke();
        var queue = data.Queue(key);
        if (queue.Count == 0 || countTypes.Count == 0) return 0;
        long now = DateTime.UtcNow.Ticks;
        var (available, waiting) = queue.Counts(now, ProtectedBudget(data, key, now, _serviceProvider));
        return (countTypes.Contains(CountType.Available) ? Math.Clamp(maximum, 0, available) : 0) +
            (countTypes.Contains(CountType.Running) ? queue.Running(now) : 0) +
            (countTypes.Contains(CountType.WaitingForRetry) ? waiting : 0);
    }

    internal static long CountQueueElements(
        ImmutableArray<QueueElement> queue,
        IList<CountType> countTypes,
        int maximum,
        long nowTicks)
    {
        bool availableRequested = countTypes.Contains(CountType.Available) && maximum > 0;
        bool runningRequested = countTypes.Contains(CountType.Running);
        bool retryRequested = countTypes.Contains(CountType.WaitingForRetry);
        if (queue.IsDefaultOrEmpty || (!availableRequested && !runningRequested && !retryRequested))
            return 0;

        int available = 0;
        long count = 0;
        foreach (QueueElement element in queue)
        {
            switch (element.GetState(nowTicks))
            {
                case QueueElementState.Available when availableRequested && available < maximum:
                    available++;
                    count++;
                    if (available == maximum && !runningRequested && !retryRequested)
                        return count;
                    break;
                case QueueElementState.Running when runningRequested:
                case QueueElementState.WaitingForRetry when retryRequested:
                    count++;
                    break;
            }
        }
        return count;
    }

    private async Task<QueueDispatchState> DoGetQueueDispatchStateAsync(string key)
    {
        await GetAndWaitForLeader(CancellationToken.None).ConfigureAwait(false);
        await WaitForLocalApplyAsync(CancellationToken.None).ConfigureAwait(false);

        return BuildQueueDispatchState(SimplePersistentState.Invoke(), key, DateTime.UtcNow.Ticks, _serviceProvider);
    }

    private static HttpBudget? ProtectedBudget(SlimDataPayload data, string key, long now, IServiceProvider? services)
    {
        if (!data.Queue(key).HasExpired(now) || !key.StartsWith("Queue:", StringComparison.Ordinal)) return null;
        string function = key["Queue:".Length..];
        if (!data.KeyValues.ContainsKey(HttpAdmissionStore.Prefix + function) ||
            HttpAdmissionStore.CaptureEnabled(data, function)) return null;
        return services?.GetService<AdmissionState>()?.Load(function).ReadBudget(data, function)?.Budget ??
            HttpAdmissionStore.Read(data, function);
    }

    internal static QueueDispatchState BuildQueueDispatchState(SlimDataPayload data, string key, long now,
        IServiceProvider? services = null)
    {
        var queue = data.Queue(key);
        if (queue.Count == 0) return QueueDispatchState.Empty;
        var (available, waiting) = queue.Counts(now, ProtectedBudget(data, key, now, services));
        List<QueueRunningReservation> reservations = [];
        foreach (var item in queue.RunningItems(now))
            reservations.Add(new(item.Id, item.GetLastReservedIp()));
        return new(available, reservations.Count, waiting, reservations);
    }

    internal static QueueDispatchState BuildQueueDispatchState(
        ImmutableArray<QueueElement> queue,
        long nowTicks)
    {
        var available = 0;
        var waitingForRetry = 0;
        var runningReservations = new List<QueueRunningReservation>();
        foreach (QueueElement element in queue)
        {
            switch (element.GetState(nowTicks))
            {
                case QueueElementState.Running:
                    runningReservations.Add(new QueueRunningReservation(element.Id, element.GetLastReservedIp()));
                    break;
                case QueueElementState.WaitingForRetry:
                    waitingForRetry++;
                    break;
                case QueueElementState.Available:
                    available++;
                    break;
            }
        }

        return new QueueDispatchState(
            available,
            runningReservations.Count,
            waitingForRetry,
            runningReservations);
    }

    private async Task WaitForLocalApplyAsync(CancellationToken cancellationToken = default)
    {
        var committedIndex = _cluster.AuditTrail.LastCommittedEntryIndex;
        if (committedIndex > 0L)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ReadBarrierTimeout);
            try
            {
                await _cluster.AuditTrail.WaitForApplyAsync(committedIndex, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SlimDataUnavailableException(
                    "Raft local log application timed out while reading SlimData.", ex);
            }
        }
    }

    private static bool TryReadExpireAtFromKeyValues(
        SlimDataPayload data,
        string key,
        out long expireAtTicks)
    {
        expireAtTicks = 0;
        if (!data.KeyValues.TryGetValue(TtlKey(key), out var raw) ||
            raw.Length < sizeof(long))
        {
            return false;
        }
        expireAtTicks = BitConverter.ToInt64(raw.Span);
        return true;
    }

    private static bool TryReadExpireAtFromHashsets(
        SlimDataPayload data,
        string key,
        out long expireAtTicks)
    {
        expireAtTicks = 0;
        if (!data.Hashsets.TryGetValue(key, out var metadata) ||
            !metadata.TryGetValue(SlimDataInterpreter.HashsetTtlField, out var raw) ||
            raw.Length < sizeof(long))
        {
            return false;
        }
        expireAtTicks = BitConverter.ToInt64(raw.Span);
        return true;
    }

    private async Task MasterWaitForLeaseToken(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (_cluster.ConsensusToken.IsCancellationRequested)
                {
                    await Task.Delay(25, timeout.Token).ConfigureAwait(false);
                    continue;
                }

                if (_cluster.LeadershipToken.IsCancellationRequested)
                    return;
                if (_cluster.TryGetLeaseToken(out var leaseToken) &&
                    !leaseToken.IsCancellationRequested)
                {
                    return;
                }

                await Task.Delay(25, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SlimDataUnavailableException("Raft quorum or leader lease is unavailable.", ex);
        }
    }

    private async Task<EndPoint> GetAndWaitForLeader(
        CancellationToken cancellationToken = default)
    {
        if (!_protocolCompatibility.IsCompatible)
        {
            throw new SlimDataUnavailableException(
                $"SlimData Raft command protocol is incompatible or unavailable: {_protocolCompatibility.Reason}");
        }

        var startedAt = Stopwatch.GetTimestamp();
        while (_cluster.Leader is null &&
               Stopwatch.GetElapsedTime(startedAt) < _timeMaxToWaitForLeader)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return _cluster.Leader?.EndPoint
               ?? throw new SlimDataUnavailableException("No Raft leader is currently available.");
    }

    private static void ThrowIfSlimDataUnavailable(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.TooManyRequests or
            HttpStatusCode.RequestTimeout or
            HttpStatusCode.GatewayTimeout)
        {
            throw new SlimDataUnavailableException(
                $"Raft quorum or leader lease is unavailable (HTTP {(int)response.StatusCode}).");
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var partition in _batchPartitions)
                await partition.Batcher.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _cluster.LeaderChanged -= OnLeaderChanged;
            CancellationTokenSource? epoch;
            using (_leaderEpochLock.EnterScope())
            {
                epoch = _leaderEpoch;
                _leaderEpoch = null;
            }
            if (epoch is not null)
            {
                await epoch.CancelAsync().ConfigureAwait(false);
                epoch.Dispose();
            }
        }
    }

    internal static int GetPartitionIndex(string key, int partitionCount)
    {
        var byteCount = Encoding.UTF8.GetByteCount(key);
        byte[]? rented = null;
        Span<byte> bytes = byteCount <= 512
            ? stackalloc byte[byteCount]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);
        try
        {
            _ = Encoding.UTF8.GetBytes(key, bytes);
            var hash = XxHash32.HashToUInt32(bytes);
            return (int)(hash & (uint)(partitionCount - 1));
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private sealed class BatchPartition(
        string kind,
        string producerId,
        MultiRateAdaptiveBatcher batcher)
    {
        public string Kind { get; } = kind;
        public string ProducerId { get; } = producerId;
        public MultiRateAdaptiveBatcher Batcher { get; } = batcher;
        public long LastSuccessfulSequence { get; set; }
    }
}
#pragma warning restore CA2252
