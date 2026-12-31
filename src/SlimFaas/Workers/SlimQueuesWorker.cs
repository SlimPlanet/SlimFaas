using System.Collections.Concurrent;
using System.Threading.Channels;
using MemoryPack;
using Microsoft.Extensions.Options;
using SlimData;
using SlimData.ClusterFiles;
using SlimFaas.Database;
using SlimFaas.Endpoints;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using SlimFaas.Workers;

using System.Globalization;
namespace SlimFaas;

internal enum DispatchKind { Ordinary, Filtered, Strict }

internal sealed record TrackedHttpRequest(
    long Generation,
    string FunctionName,
    CustomRequest CustomRequest,
    string Id,
    int TryNumber,
    string TargetIp,
    string ActivityId,
    Stream? OffloadedStream,
    CancellationTokenSource Cancellation,
    IReadOnlySet<int> HttpStatusRetries,
    string? DispatchToken = null,
    DispatchKind Kind = DispatchKind.Ordinary)
{
    internal volatile bool OwnershipCancelled;
}

internal readonly record struct CompletedHttpRequest(
    TrackedHttpRequest Request,
    int StatusCode,
    Exception? Error)
{
    internal string Source => Error switch
    {
        HttpPreparationException => "Preparation",
        OperationCanceledException => "DeliveryTimeout",
        null => "Http",
        _ => "Transport"
    };
}

internal readonly record struct Awaiting202Request(string Id, string TargetIp, string ActivityId);

internal sealed record PreparedHttpMessage(
    QueueData Message,
    CustomRequest Request,
    Stream? OffloadedStream);

public class SlimQueuesWorker(
    ISlimFaasQueue slimFaasQueue,
    IReplicasService replicasService,
    HistoryHttpMemoryService historyHttpService,
    ILogger<SlimQueuesWorker> logger,
    ISendClient sendClient,
    ISlimDataStatus slimDataStatus,
    IMasterService masterService,
    IClusterFileSync fileSync,
    IDatabaseService db,
    IOptions<WorkersOptions> workersOptions,
    NetworkActivityTracker activityTracker,
    SlimDataQueueSignal? queueSignal = null,
    SlimFaas.DeadLetters.DeadLetterService? deadLetters = null,
    HttpAdmission? admission = null,
    IOptions<SlimFaasOptions>? runtimeOptions = null)
    : BackgroundService
{
    public const string SlimfaasElementId = "SlimFaas-Element-Id";
    public const string SlimfaasTryNumber = "SlimFaas-Try-Number";
    public const string SlimfaasLastTry = "Slimfaas-Last-Try";
    private const int OffloadedBodyUnavailableStatusCode = 500;
    private const int MaximumConcurrentOffloadPreparations = 32;
    private const int MaximumOffloadCleanupBatchSize = 32;

    private readonly int _maximumIdleWaitMilliseconds = workersOptions.Value.QueuesDelayMilliseconds;
    private readonly SlimDataQueueSignal _queueSignal = queueSignal ?? new SlimDataQueueSignal();
    private readonly long _initialSignalVersion = queueSignal?.Version ?? 0;
    private readonly ConcurrentQueue<CompletedHttpRequest> _completedRequests = new();
    private readonly Dictionary<string, Dictionary<string, QueueData>> _supersedingReservations = new(StringComparer.Ordinal);
    private readonly Channel<string> _terminalOffloadCleanup = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
    private long _trackingGeneration;
    private CancellationToken _shutdown;
    private Task _returning = Task.CompletedTask;
    private int _observing;
    private string? _gatedFunction;
    private string? _releasePath;

    internal sealed class DispatchProgress
    {
        internal int Cycles { get; set; }
        internal string? LastTarget { get; set; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long observedSignalVersion = _initialSignalVersion;
        await slimDataStatus.WaitForReadyAsync().ConfigureAwait(false);
        if (runtimeOptions?.Value.Orchestrator is "Process" or "Local" &&
            workersOptions.Value.LocalQueueStartFile is { Length: > 0 } release)
        {
            if (Environment.GetEnvironmentVariable("SLIMFAAS_BENCHMARK_GATED_FUNCTION") is { Length: > 0 } gated)
            {
                _gatedFunction = gated;
                _releasePath = release;
            }
            else
            {
                while (!File.Exists(release))
                    await Task.Delay(100, stoppingToken).ConfigureAwait(false);
            }
        }
        var processingRequests = new Dictionary<string, Dictionary<string, TrackedHttpRequest>>(StringComparer.Ordinal);
        var awaiting202Requests = new Dictionary<string, List<Awaiting202Request>>(StringComparer.Ordinal);
        var progressByFunction = new Dictionary<string, DispatchProgress>(StringComparer.Ordinal);
        // Arm one drain deadline at host stop, including a publication already
        // in progress. Never resubmit the same prefix just because stop started.
        using var shutdown = new CancellationTokenSource();
        _shutdown = shutdown.Token;
        using var registration = stoppingToken.Register(static source =>
            ((CancellationTokenSource)source!).CancelAfter(TimeSpan.FromSeconds(2)), shutdown);
        Task cleanupTask = RunTerminalOffloadCleanupAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                long previousVersion = observedSignalVersion;
                observedSignalVersion = await _queueSignal.WaitForChangeAsync(
                    observedSignalVersion,
                    TimeSpan.FromMilliseconds(_maximumIdleWaitMilliseconds),
                    stoppingToken).ConfigureAwait(false);
                AsyncQueueTelemetry.RecordWake(
                    "http",
                    observedSignalVersion == previousVersion
                        ? "fallback"
                        : _completedRequests.IsEmpty ? "mutation" : "completion");
                using IDisposable cycle = AsyncQueueTelemetry.MeasureCycle("http");
                await DoOneCycleAsync(
                    progressByFunction,
                    processingRequests,
                    awaiting202Requests,
                    stoppingToken, shutdown.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            // A response or a cancelled discovery may finish after the first
            // empty read. Observe the version before inspecting either source.
            try
            {
                while (!shutdown.IsCancellationRequested)
                {
                    long version = _queueSignal.Version;
                    bool observing = Volatile.Read(ref _observing) > 0;
                    if (!_completedRequests.IsEmpty)
                    {
                        await DrainCompletedRequestsAsync(processingRequests, awaiting202Requests,
                            stoppingToken, shutdown.Token).ConfigureAwait(false);
                        continue;
                    }
                    if (!observing) break;
                    await _queueSignal.WaitForChangeAsync(version, Timeout.InfiniteTimeSpan, shutdown.Token)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            catch (Exception exception) { logger.LogGlobalErrorInSlimFaasWorker(exception); }
            try { await _returning.WaitAsync(shutdown.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            await ClearLocalTrackingAsync(processingRequests, awaiting202Requests).ConfigureAwait(false);
            _terminalOffloadCleanup.Writer.TryComplete();
            await cleanupTask.ConfigureAwait(false);
        }
    }

    internal async Task DoOneCycleAsync(
        Dictionary<string, DispatchProgress> progressByFunction,
        Dictionary<string, Dictionary<string, TrackedHttpRequest>> processingRequests,
        Dictionary<string, List<Awaiting202Request>> awaiting202Requests,
        CancellationToken stoppingToken, CancellationToken shutdown = default)
    {
        try
        {
            // These deliveries were already reserved through Raft. Preserve
            // their completed responses before a role change clears tracking;
            // a follower can forward the callback to the current leader.
            await DrainCompletedRequestsAsync(processingRequests, awaiting202Requests, stoppingToken, shutdown).ConfigureAwait(false);
            stoppingToken.ThrowIfCancellationRequested();
            if (!masterService.IsMaster)
            {
                await ClearLocalTrackingAsync(processingRequests, awaiting202Requests).ConfigureAwait(false);
                return;
            }

            var leadership = admission?.CaptureLeadership();
            DeploymentsInformations deployments = replicasService.Deployments;
            foreach (DeploymentInformation function in deployments.Functions)
            {
                string functionName = function.Deployment;
                if (functionName == _gatedFunction)
                {
                    if (!File.Exists(_releasePath)) continue;
                    _gatedFunction = null;
                }
                Dictionary<string, TrackedHttpRequest> active = GetOrAdd(processingRequests, functionName);
                List<Awaiting202Request> awaiting202 = GetOrAdd(awaiting202Requests, functionName);
                var progress = GetOrAdd(progressByFunction, functionName);

                if (admission is not null)
                    await admission.ExpireCallbacksAsync(functionName, QueueOffloadCleanup).ConfigureAwait(false);
                QueueDispatchState queueState;
                using (AsyncQueueTelemetry.MeasureSnapshot("http"))
                {
                    queueState = await slimFaasQueue
                        .GetDispatchStateAsync(functionName)
                        .WaitAsync(stoppingToken).ConfigureAwait(false);
                }
                stoppingToken.ThrowIfCancellationRequested();
                if (leadership is { } original && !admission!.IsLeader(original)) return;
                CompleteAwaiting202(functionName, awaiting202, queueState.RunningReservations);

                int locallyReserved = 0;
                for (var index = 0; index < queueState.RunningReservations.Count; index++)
                {
                    if (active.ContainsKey(queueState.RunningReservations[index].Id))
                        locallyReserved++;
                }
                if (locallyReserved < active.Count)
                {
                    // A reservation can expire while its HTTP request or known
                    // completion is still locally owned. A slow snapshot may
                    // also have let completions arrive after the first drain.
                    // Persist them before another dequeue can reserve these IDs;
                    // otherwise a free slot can redispatch the same message.
                    await DrainCompletedRequestsAsync(processingRequests, awaiting202Requests, stoppingToken, shutdown).ConfigureAwait(false);
                    continue;
                }

                int readyPods = function.Pods?.Count(pod =>
                    pod.Ready == true && !string.IsNullOrEmpty(pod.Ip)) ?? 1;
                int maximumParallelism = Math.Min(
                    function.NumberParallelRequest,
                    readyPods * function.NumberParallelRequestPerPod);
                int inFlight = Math.Max(active.Count, queueState.Running);
                int availableSlots = Math.Max(0, maximumParallelism - inFlight);
                UpdateLastCallIfWorkRemains(
                    function.Replicas,
                    progress,
                    functionName,
                    active.Count,
                    function.Admission?.SelectPod == true ? queueState.Available + queueState.Running : queueState.TotalPending);

                if (_supersedingReservations.TryGetValue(functionName, out var held) && held.Count > 0)
                    continue;

                if (function.Replicas == 0 || queueState.Available <= 0 || availableSlots <= 0)
                    continue;
                bool hasReadyContainer = function.Pods?.Any(pod => pod.Ready == true) == true;
                if (!hasReadyContainer || !function.EndpointReady)
                    continue;

                int maximumMessages = Math.Min(availableSlots, queueState.Available);
                if (maximumMessages > 1 && !UsesAdmission(function))
                {
                    // More pushes can commit between this snapshot and the replicated pop.
                    // Offer up to one more batch of the observed size, bounded by free slots.
                    // The state machine reserves only ready items at apply time.
                    maximumMessages += Math.Min(maximumMessages, availableSlots - maximumMessages);
                }

                await DispatchRequestsAsync(
                    active,
                    progress,
                    maximumMessages,
                    queueState.RunningReservations,
                    function,
                    leadership, stoppingToken).ConfigureAwait(false);
            }
            if (progressByFunction.Count > deployments.Functions.Count)
            {
                var current = deployments.Functions.Select(f => f.Deployment).ToHashSet(StringComparer.Ordinal);
                foreach (string key in progressByFunction.Keys)
                    if (!current.Contains(key)) progressByFunction.Remove(key);
            }
        }
        catch (Exception exception)
        {
            logger.LogGlobalErrorInSlimFaasWorker(exception);
        }
    }

    private static bool UsesAdmission(DeploymentInformation function) =>
        function.Admission is { } policy && (policy.Strict || policy.Async.UseMetrics);

    private async Task DispatchRequestsAsync(
        Dictionary<string, TrackedHttpRequest> active,
        DispatchProgress progress,
        int maximumMessages,
        IReadOnlyList<QueueRunningReservation> runningReservations,
        DeploymentInformation function,
        HttpAdmission.Leadership? leadership, CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        string functionName = function.Deployment;
        IList<QueueData>? messages;
        IList<string> reservedIps;
        if (UsesAdmission(function))
        {
            reservedIps = Array.Empty<string>();
            messages = await admission!.DequeueAsync(function, slimFaasQueue, runningReservations,
                maximumMessages, leadership, progress.LastTarget, stoppingToken).ConfigureAwait(false);
        }
        else
        {
            var proxy = new Proxy(replicasService, functionName);
            string[] alreadyUsedIps = runningReservations
                .Select(reservation => reservation.ReservedIp)
                .Where(ip => !string.IsNullOrWhiteSpace(ip))
                .ToArray();
            reservedIps = proxy.ReserveNextIPs(function.NumberParallelRequestPerPod,
                maximumMessages, alreadyUsedIps, progress.LastTarget);
            if (reservedIps.Count == 0)
            {
                logger.LogAllPodsSaturatedForSkippingDequeue(functionName);
                return;
            }

            using (AsyncQueueTelemetry.MeasureDequeue("http"))
            {
                stoppingToken.ThrowIfCancellationRequested();
                if (leadership is { } original && !admission!.IsLeader(original)) return;
                messages = await slimFaasQueue.DequeueAsync(functionName, reservedIps.Count, reservedIps)
                    .ConfigureAwait(false);
            }
        }
        if (messages is null || messages.Count == 0)
            return;

        // A stream sharing these slots can also cause a proposal to be skipped within the batch.
        progress.LastTarget = messages[^1].ReservedIp;
        if (logger.IsEnabled(LogLevel.Trace))
        {
            foreach (QueueData message in messages)
                logger.LogAsyncDeliveryStage("dequeue-result", functionName, message.Id, message.TryNumber,
                    Volatile.Read(ref _trackingGeneration), message.ReservedIp, null);
        }

        await DispatchReservedMessagesAsync(active, messages, reservedIps, function, stoppingToken, leadership).ConfigureAwait(false);
    }

    internal async Task DispatchReservedMessagesAsync(
        Dictionary<string, TrackedHttpRequest> active,
        IList<QueueData> messages,
        IList<string> reservedIps,
        DeploymentInformation function,
        CancellationToken stoppingToken, HttpAdmission.Leadership? leadership = null)
    {
        string functionName = function.Deployment;
        var proxy = new Proxy(replicasService, functionName);
        leadership ??= admission?.CaptureLeadership();
        var (preparedMessages, abort) = await PrepareMessagesAsync(
            functionName,
            function.Admission?.Strict == true,
            messages,
            active,
            stoppingToken).ConfigureAwait(false);
        bool selectPod = UsesAdmission(function);
        // Keep service-URL routing when configured. An addressable reservation
        // is always pinned, so a failed lookup cannot spill onto another pod.
        bool pin = selectPod || admission?.RoutesToPod == true;
        for (var index = 0; index < preparedMessages.Length; index++)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                await ReturnBatchAsync(functionName, preparedMessages[index..], stoppingToken).ConfigureAwait(false);
                stoppingToken.ThrowIfCancellationRequested();
            }
            if (abort || leadership is { } original && !admission!.IsLeader(original))
            {
                await ReturnBatchAsync(functionName, preparedMessages[index..], stoppingToken).ConfigureAwait(false);
                return;
            }
            PreparedHttpMessage? prepared = preparedMessages[index];
            if (prepared is null)
                continue;
            QueueData message = prepared.Message;
            CustomRequest customRequest = prepared.Request;
            logger.LogSending(customRequest.Method, customRequest.Path, customRequest.Query);
            Stream? offloadedStream = prepared.OffloadedStream;

            historyHttpService.SetTickLastCall(functionName, DateTime.UtcNow.Ticks);
            customRequest.Headers.RemoveAll(header =>
                string.Equals(header.Key, SlimfaasElementId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(header.Key, SlimfaasTryNumber, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(header.Key, SlimfaasLastTry, StringComparison.OrdinalIgnoreCase));
            Streams.StreamPublisher.AttachToken(customRequest, message);
            customRequest.Headers.Add(new CustomHeader(SlimfaasElementId, [message.Id]));
            customRequest.Headers.Add(new CustomHeader(
                SlimfaasLastTry,
                [message.IsLastTry.ToString().ToLowerInvariant()]));
            customRequest.Headers.Add(new CustomHeader(SlimfaasTryNumber, [message.TryNumber.ToString(CultureInfo.InvariantCulture)]));
            string reservedIp = !string.IsNullOrWhiteSpace(message.ReservedIp)
                ? message.ReservedIp
                : index < reservedIps.Count ? reservedIps[index] : string.Empty;
            string? pinned = null;
            if (admission is not null && message.ProducerToken is not null)
            {
                if (pin) pinned = admission.AsyncAddress(function, reservedIp);
                if (pin && pinned is null || !admission.OwnsAttempt(functionName, message))
                {
                    await ReturnBatchAsync(functionName, preparedMessages[index..], stoppingToken).ConfigureAwait(false);
                    return;
                }
            }
            var configuration = new SlimFaasDefaultConfiguration
            {
                DispatchDeadline = message.ProducerToken is not null && message.HttpTimeoutTicks > 0
                    ? admission?.Deadline(message, function, reservedIp, pinned, leadership, stoppingToken) : null,
                RequireDeliveryOutcome = function.Admission?.Strict == true,
                Transport = function.Configuration.HttpTransport,
                HttpTimeout = function.Configuration.DefaultAsync.HttpTimeout,
                TimeoutRetries = [],
                HttpStatusRetries = []
            };
#pragma warning disable CA2000 // owned by the in-flight request bookkeeping, disposed on completion
            var requestCancellation = new CancellationTokenSource();
#pragma warning restore CA2000
            string activityId = activityTracker.Record(
                NetworkActivityTracker.EventTypes.Dequeue, NetworkActivityTracker.Actors.SlimFaas,
                functionName, functionName, targetPod: reservedIp);
            Task<HttpResponseMessage> responseTask;
            if (logger.IsEnabled(LogLevel.Trace))
                logger.LogAsyncDeliveryStage("http-dispatch-starting", functionName, message.Id, message.TryNumber,
                    Volatile.Read(ref _trackingGeneration), reservedIp, null);
            try
            {
                responseTask = sendClient.SendHttpRequestAsync(
                    customRequest,
                    configuration,
                    pinned,
                    requestCancellation,
                    pinned is null ? proxy : null,
                    reservedIp,
                    NetworkActivityTracker.Actors.SlimFaas,
                    null,
                    offloadedStream,
                    activityQueueName: functionName,
                    activityCorrelationId: activityId);
            }
            catch
            {
                requestCancellation.Dispose();
                if (offloadedStream is not null)
                    await offloadedStream.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var tracked = new TrackedHttpRequest(
                Volatile.Read(ref _trackingGeneration),
                functionName,
                customRequest,
                message.Id,
                message.TryNumber,
                reservedIp,
                activityId,
                offloadedStream,
                requestCancellation,
                function.Configuration.DefaultAsync.HttpStatusRetries.ToHashSet(),
                message.ProducerToken, function.Admission?.Strict == true ? DispatchKind.Strict :
                    selectPod ? DispatchKind.Filtered : DispatchKind.Ordinary);
            active[message.Id] = tracked;
            _ = ObserveCompletionAsync(responseTask, tracked);
        }
    }

    private async Task ReturnBatchAsync(string function, PreparedHttpMessage?[] prepared, CancellationToken stoppingToken)
    {
        // Start all proof-bound returns before touching a body. The hosted
        // worker drains known outcomes concurrently under the same stop timer.
        bool stopping = stoppingToken.IsCancellationRequested;
        using var standalone = stopping && !_shutdown.CanBeCanceled ? new CancellationTokenSource(TimeSpan.FromSeconds(2)) : null;
        var token = stopping ? standalone?.Token ?? _shutdown : CancellationToken.None;
        List<Task> pending = [];
        if (admission is not null)
            foreach (var item in prepared)
                if (item?.Message.ProducerToken is not null)
                    pending.Add(ReturnAsync(item.Message));
        foreach (var item in prepared)
            if (item?.OffloadedStream is { } stream) pending.Add(DisposeAsync(stream));
        var work = Task.WhenAll(pending);
        if (stopping && standalone is null)
        {
            _returning = Task.WhenAll(_returning, work);
            return;
        }
        try
        {
            if (stopping) await work.WaitAsync(token).ConfigureAwait(false);
            else await work.WaitAsync(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            if (_shutdown.CanBeCanceled) _returning = Task.WhenAll(_returning, work);
        }
        catch (TimeoutException exception) { logger.LogGlobalErrorInSlimFaasWorker(exception); }

        async Task ReturnAsync(QueueData message)
        {
            try { await admission!.ReturnUnsentAsync(function, message, token).ConfigureAwait(false); }
            catch (Exception exception) { logger.LogGlobalErrorInSlimFaasWorker(exception); }
        }

        async Task DisposeAsync(Stream stream)
        {
            try { await stream.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { logger.LogGlobalErrorInSlimFaasWorker(exception); }
        }
    }

    private async Task<(PreparedHttpMessage?[] Items, bool Abort)> PrepareMessagesAsync(
        string functionName,
        bool strict,
        IList<QueueData> messages,
        Dictionary<string, TrackedHttpRequest> active,
        CancellationToken cancellationToken)
    {
        var prepared = new PreparedHttpMessage?[messages.Count];
        var offloadedIndexes = new List<int>();
        bool abort = false;
        for (var index = 0; index < messages.Count; index++)
        {
            QueueData message = messages[index];
            if (active.TryGetValue(message.Id, out TrackedHttpRequest? owned))
            {
                // A reservation can expire between the read snapshot and the
                // next dequeue timestamp. Keep the HTTP exchange and its result
                // instead of overwriting the owner or starting a parallel send.
                if (message.TryNumber > owned.TryNumber)
                {
                    // An undispatched retry with a proof can be returned now.
                    // Only legacy queues without transaction tokens need local handoff.
                    if (admission is not null && message.ProducerToken is not null)
                        await admission.ReturnUnsentAsync(functionName, message, CancellationToken.None);
                    else GetOrAdd(_supersedingReservations, functionName)[message.Id] = message;
                }
                logger.LogAsyncDeliveryStage("reservation-already-locally-owned", functionName, message.Id,
                    message.TryNumber, owned.Generation, message.ReservedIp, null);
                continue;
            }
            CustomRequest request;
            Stream? inlineBody;
            try
            {
                (request, inlineBody) = QueuedHttpRequestCodec.DeserializeForDispatch(message.Data);
            }
            catch (Exception exception)
            {
                logger.LogUnableToDeserializeAsyncRequestFunctionName(exception, functionName, message.Id);
                if (!await FailPreparationAsync(functionName, message.Id, message.ProducerToken, strict,
                        StatusCodes.Status500InternalServerError)) abort = true;
                continue;
            }

            prepared[index] = new PreparedHttpMessage(message, request, inlineBody);
            if (!string.IsNullOrEmpty(request.OffloadedFileId))
                offloadedIndexes.Add(index);
        }

        if (offloadedIndexes.Count == 0 || abort)
            return (prepared, abort);

        try
        {
            await Parallel.ForEachAsync(
                offloadedIndexes,
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = MaximumConcurrentOffloadPreparations
                },
                async (index, token) =>
                {
                    PreparedHttpMessage message = prepared[index]!;
                    Stream? stream = await OpenOffloadedBodyAsync(
                        message.Message.Id,
                        message.Request,
                        token).ConfigureAwait(false);
                    if (stream is not null)
                    {
                        prepared[index] = message with { OffloadedStream = stream };
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    prepared[index] = null;
                    if (!await FailPreparationAsync(functionName, message.Message.Id,
                            message.Message.ProducerToken, strict, OffloadedBodyUnavailableStatusCode))
                        Volatile.Write(ref abort, true);
                }).ConfigureAwait(false);
        }
        catch
        {
            await ReturnBatchAsync(functionName, prepared, cancellationToken);
            throw;
        }

        // Preparation may complete out of order, but dispatch below consumes this indexed
        // array in the original dequeue order and therefore preserves FIFO delivery order.
        return (prepared, abort);
    }

    private async Task<Stream?> OpenOffloadedBodyAsync(
        string queueElementId,
        CustomRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.OffloadedFileId))
            return null;

        try
        {
            string metadataKey = DataFileKeys.MetaKey(request.OffloadedFileId);
            byte[]? metadataBytes = await db.GetAsync(metadataKey).ConfigureAwait(false);
            if (metadataBytes is null || metadataBytes.Length == 0)
            {
                logger.LogUnableToLoadOffloadedBodyFor2(request.OffloadedFileId, "metadata not found", queueElementId);
                return null;
            }

            DataSetMetadata? metadata = MemoryPackSerializer.Deserialize<DataSetMetadata>(metadataBytes);
            if (metadata is null || string.IsNullOrWhiteSpace(metadata.Sha256Hex))
            {
                logger.LogUnableToLoadOffloadedBodyFor2(request.OffloadedFileId, "metadata invalid", queueElementId);
                return null;
            }
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogLoadedOffloadedMetadataMetaKeyTags(metadataKey, FormatTags(metadata.Tags));
            }

            FilePullResult pulled = await fileSync.PullFileIfMissingAsync(
                request.OffloadedFileId,
                metadata.Sha256Hex,
                null,
                cancellationToken).ConfigureAwait(false);
            if (pulled.Stream is null)
            {
                logger.LogUnableToLoadOffloadedBodyFor2(request.OffloadedFileId, "file not found in cluster", queueElementId);
            }
            return pulled.Stream;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger.LogUnableToLoadOffloadedBodyFor(exception, request.OffloadedFileId, queueElementId);
            return null;
        }
    }

    internal async Task ObserveCompletionAsync(
        Task<HttpResponseMessage> responseTask,
        TrackedHttpRequest request)
    {
        Interlocked.Increment(ref _observing);
        HttpResponseMessage? response = null;
        Exception? error = null;
        try
        {
            try { response = await responseTask.ConfigureAwait(false); }
            catch (OperationCanceledException) when (request.OwnershipCancelled)
            {
                // Demotion is not an HTTP outcome.
                return;
            }
            catch (Exception exception) { error = exception; }

            int statusCode = response is null ? 500 : (int)response.StatusCode;
            // Publish before either disposal can suspend or throw. The sole
            // queue reader may already be entering its final shutdown drain.
            _completedRequests.Enqueue(new CompletedHttpRequest(request, statusCode, error));
            logger.LogAsyncDeliveryStage(error is null ? "send-operation-result" : "delivery-failed",
                request.FunctionName, request.Id, request.TryNumber, request.Generation, request.TargetIp, statusCode);
        }
        finally
        {
            Interlocked.Decrement(ref _observing);
            _queueSignal.Pulse();
            try { response?.Dispose(); }
            catch (Exception exception) { logger.LogGlobalErrorInSlimFaasWorker(exception); }
            try
            {
                if (request.OffloadedStream is not null)
                    await request.OffloadedStream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) { logger.LogGlobalErrorInSlimFaasWorker(exception); }
            request.Cancellation.Dispose();
        }
    }

    private async Task DrainCompletedRequestsAsync(
        Dictionary<string, Dictionary<string, TrackedHttpRequest>> processingRequests,
        Dictionary<string, List<Awaiting202Request>> awaiting202Requests,
        CancellationToken stoppingToken, CancellationToken shutdown = default)
    {
        // Bound this pass to the initial prefix so that released slots can refill.
        // Completions arriving during persistence already signal the next cycle.
        int remaining = _completedRequests.Count;
        if (remaining == 0) return;
        long generation = Volatile.Read(ref _trackingGeneration);
        var callbacks = new Dictionary<string, List<QueueItemStatus>>(StringComparer.Ordinal);
        var completedBatches = new Dictionary<string, List<CompletedHttpRequest>>(StringComparer.Ordinal);
        var terminalOffloads = new List<string>();
        List<CompletedHttpRequest>? unavailableRetries = null;
        try
        {
            while (remaining-- > 0 && _completedRequests.TryPeek(out CompletedHttpRequest completed))
            {
                TrackedHttpRequest request = completed.Request;
                if (completed.Error is HttpPreparationException { Expired: true } && request.DispatchToken is { } token)
                {
                    if (callbacks.Count != 0) break;
                    await admission!.ReturnUnsentAsync(request.FunctionName, request.Id, request.TryNumber, token, shutdown);
                    _completedRequests.TryDequeue(out _);
                    if (processingRequests.TryGetValue(request.FunctionName, out var activeRequests) &&
                        activeRequests.TryGetValue(request.Id, out var tracked) && ReferenceEquals(request, tracked))
                        activeRequests.Remove(request.Id);
                    RecordCompletion(request.FunctionName, request.TargetIp, request.ActivityId);
                    continue;
                }
                if (admission is not null && request.DispatchToken is not null)
                {
                    if (callbacks.Count != 0) break;
                    // One reader. Leave the prefix intact until persistence succeeds.
                    List<Task<SlimDataBatchOperationResult>> pending = [];
                    foreach (var next in _completedRequests)
                    {
                        var owner = next.Request;
                        if (pending.Count > remaining || pending.Count == 128 || owner.DispatchToken is null ||
                            owner.FunctionName != request.FunctionName ||
                            _supersedingReservations.GetValueOrDefault(owner.FunctionName)?.ContainsKey(owner.Id) == true ||
                            next.Error is HttpPreparationException { Expired: true })
                            break;
                        pending.Add(admission!.CompleteAsync(owner.FunctionName, owner.Id, next.StatusCode,
                            owner.DispatchToken, next.Source, worker: owner.Kind != DispatchKind.Strict, shutdown: shutdown));
                    }
                    remaining -= pending.Count - 1; // The loop already counted the head.
                    foreach (var result in await Task.WhenAll(pending).WaitAsync(shutdown))
                    {
                        if (!_completedRequests.TryDequeue(out var settled)) break;
                        var owner = settled.Request;
                        if (processingRequests.TryGetValue(owner.FunctionName, out var owned) &&
                            owned.TryGetValue(owner.Id, out var current) && ReferenceEquals(owner, current))
                            owned.Remove(owner.Id);
                        if (result.Applied && settled.StatusCode == 202)
                            GetOrAdd(awaiting202Requests, owner.FunctionName).Add(new(owner.Id, owner.TargetIp, owner.ActivityId));
                        else
                        {
                            RecordCompletion(owner.FunctionName, owner.TargetIp, owner.ActivityId);
                            if (result.ElementId == owner.Id &&
                                owner.CustomRequest.OffloadedFileId is { Length: > 0 } fileId)
                                terminalOffloads.Add(fileId);
                        }
                    }
                    continue;
                }
                if (request.Generation != generation)
                {
                    logger.LogAsyncDeliveryStage("stale-generation-completion", request.FunctionName, request.Id,
                        request.TryNumber, request.Generation, request.TargetIp, completed.StatusCode);
                    _completedRequests.TryDequeue(out _);
                    continue;
                }

                if (_supersedingReservations.TryGetValue(request.FunctionName, out var held) &&
                    held.TryGetValue(request.Id, out QueueData? retry))
                {
                    bool nonterminal = completed.Error is not null || completed.StatusCode == StatusCodes.Status202Accepted ||
                                       request.HttpStatusRetries.Contains(completed.StatusCode);
                    if (nonterminal && !stoppingToken.IsCancellationRequested && masterService.IsMaster)
                    {
                        if (retry.LastRetryTimeTicks > 0 && retry.HttpTimeoutTicks > 0 &&
                            DateTime.UtcNow.Ticks - retry.LastRetryTimeTicks >= retry.HttpTimeoutTicks)
                        {
                            // Do not extend an expired queue reservation or apply
                            // the older failure to it. Raft's normal retry/DLQ
                            // policy decides whether another attempt is eligible.
                            _completedRequests.TryDequeue(out _);
                            held.Remove(request.Id);
                            if (processingRequests.TryGetValue(request.FunctionName, out var expiredActive))
                                expiredActive.Remove(request.Id);
                            logger.LogAsyncDeliveryStage("reserved-retry-expired-before-transport", request.FunctionName,
                                request.Id, retry.TryNumber, generation, retry.ReservedIp, completed.StatusCode);
                            RecordCompletion(request.FunctionName, request.TargetIp, request.ActivityId);
                            continue;
                        }
                        DeploymentInformation? function = replicasService.Deployments.FindFunction(request.FunctionName);
                        if (function is null || function.Replicas == 0 || !function.EndpointReady ||
                            function.Pods?.Any(pod => pod.Ready == true && !string.IsNullOrEmpty(pod.Ip)) != true)
                        {
                            _completedRequests.TryDequeue(out _);
                            (unavailableRetries ??= []).Add(completed);
                            continue;
                        }
                        Dictionary<string, TrackedHttpRequest> active = GetOrAdd(processingRequests, request.FunctionName);
                        _completedRequests.TryDequeue(out _);
                        held.Remove(request.Id);
                        active.Remove(request.Id);
                        try
                        {
                            // This retry is already reserved in Raft. A failure
                            // from the old exchange must not consume it through
                            // an ID-only callback aimed at the newer reservation.
                            logger.LogAsyncDeliveryStage("resume-reserved-retry", request.FunctionName, request.Id,
                                retry.TryNumber, generation, retry.ReservedIp, completed.StatusCode);
                            await DispatchReservedMessagesAsync(active, [retry], [request.TargetIp], function,
                                stoppingToken).ConfigureAwait(false);
                        }
                        catch
                        {
                            if (!active.ContainsKey(request.Id))
                            {
                                active[request.Id] = request;
                                held[request.Id] = retry;
                                _completedRequests.Enqueue(completed);
                            }
                            throw;
                        }
                        continue;
                    }
                    held.Remove(request.Id);
                    if (nonterminal)
                    {
                        // A follower can persist a known terminal response, but
                        // must leave a newer reserved attempt to the leader.
                        _completedRequests.TryDequeue(out _);
                        if (processingRequests.TryGetValue(request.FunctionName, out var active))
                            active.Remove(request.Id);
                        logger.LogAsyncDeliveryStage("reserved-retry-owner-lost", request.FunctionName, request.Id,
                            retry.TryNumber, generation, retry.ReservedIp, completed.StatusCode);
                        RecordCompletion(request.FunctionName, request.TargetIp, request.ActivityId);
                        continue;
                    }
                }

                if (deadLetters?.IsManaged(request.FunctionName) == true)
                {
                    var function = replicasService.Deployments.FindFunction(request.FunctionName);
                    if (function is not null)
                        await deadLetters.ConfigureAsync(function).WaitAsync(shutdown).ConfigureAwait(false);
                    bool awaiting = completed.StatusCode == 202 && completed.Error is null;
                    logger.LogAsyncDeliveryStage("managed-ack-request", request.FunctionName, request.Id,
                        request.TryNumber, request.Generation, request.TargetIp, completed.StatusCode);
                    await deadLetters.MutateAsync(new()
                    {
                        Action = awaiting ? DeadLetterAction.AwaitingCallback : DeadLetterAction.Complete,
                        Function = request.FunctionName, ElementId = request.Id, HttpStatus = completed.StatusCode,
                        Source = completed.Error is OperationCanceledException ? "DeliveryTimeout"
                            : completed.Error is not null ? "Transport" : "Http"
                    }).WaitAsync(shutdown).ConfigureAwait(false);
                    logger.LogAsyncDeliveryStage("managed-ack-command-confirmed", request.FunctionName, request.Id,
                        request.TryNumber, request.Generation, request.TargetIp, completed.StatusCode);
                    _completedRequests.TryDequeue(out _);
                    if (processingRequests.TryGetValue(request.FunctionName, out var managedActive))
                        managedActive.Remove(request.Id);
                    if (awaiting)
                        GetOrAdd(awaiting202Requests, request.FunctionName).Add(new(request.Id, request.TargetIp, request.ActivityId));
                    else
                        RecordCompletion(request.FunctionName, request.TargetIp, request.ActivityId);
                    continue;
                }

                historyHttpService.SetTickLastCall(request.FunctionName, DateTime.UtcNow.Ticks);
                if (completed.Error is not null)
                {
                    logger.LogAsyncRequestFailedFor(completed.Error, request.FunctionName, request.Id);
                }
                else
                {
                    logger.LogAsyncFunction(request.CustomRequest.Method, request.CustomRequest.Path, request.CustomRequest.Query, completed.StatusCode);
                }

                if (completed.StatusCode == StatusCodes.Status202Accepted && completed.Error is null)
                {
                    logger.LogAsyncDeliveryStage("awaiting-function-callback", request.FunctionName, request.Id,
                        request.TryNumber, request.Generation, request.TargetIp, completed.StatusCode);
                    _completedRequests.TryDequeue(out _);
                    if (processingRequests.TryGetValue(request.FunctionName, out var awaitingActive))
                        awaitingActive.Remove(request.Id);
                    GetOrAdd(awaiting202Requests, request.FunctionName)
                        .Add(new Awaiting202Request(request.Id, request.TargetIp, request.ActivityId));
                    continue;
                }

                if (!callbacks.TryGetValue(request.FunctionName, out List<QueueItemStatus>? statuses))
                {
                    statuses = [];
                    callbacks.Add(request.FunctionName, statuses);
                    completedBatches.Add(request.FunctionName, []);
                }
                statuses.Add(new QueueItemStatus(request.Id, completed.StatusCode));
                completedBatches[request.FunctionName].Add(completed);
                _completedRequests.TryDequeue(out _);
            }

            foreach ((string functionName, List<QueueItemStatus> statuses) in callbacks)
            {
                if (logger.IsEnabled(LogLevel.Trace))
                {
                    foreach (CompletedHttpRequest completed in completedBatches[functionName])
                        logger.LogAsyncDeliveryStage("ack-request", functionName, completed.Request.Id,
                            completed.Request.TryNumber, completed.Request.Generation, completed.Request.TargetIp, completed.StatusCode);
                }
                await slimFaasQueue.ListCallbackAsync(
                    functionName,
                    new ListQueueItemStatus { Items = statuses }).WaitAsync(shutdown).ConfigureAwait(false);
                List<CompletedHttpRequest> committed = completedBatches[functionName];
                completedBatches.Remove(functionName);
                foreach (CompletedHttpRequest completed in committed)
                {
                    TrackedHttpRequest request = completed.Request;
                    logger.LogAsyncDeliveryStage("ack-command-confirmed", functionName, request.Id, request.TryNumber,
                        request.Generation, request.TargetIp, completed.StatusCode);
                    if (processingRequests.TryGetValue(functionName, out var active))
                        active.Remove(request.Id);
                    RecordCompletion(functionName, request.TargetIp, request.ActivityId);
                    if (!string.IsNullOrEmpty(request.CustomRequest.OffloadedFileId) &&
                        !request.HttpStatusRetries.Contains(completed.StatusCode))
                    {
                        terminalOffloads.Add(request.CustomRequest.OffloadedFileId);
                    }
                }
            }
        }
        finally
        {
            if (unavailableRetries is not null)
            {
                foreach (CompletedHttpRequest completed in unavailableRetries)
                    _completedRequests.Enqueue(completed);
            }
            // A failed callback must keep its known application response and
            // capacity reservation. Retry persistence without another delivery.
            foreach (List<CompletedHttpRequest> pending in completedBatches.Values)
            {
                foreach (CompletedHttpRequest completed in pending)
                {
                    logger.LogAsyncDeliveryStage("ack-outcome-unknown", completed.Request.FunctionName,
                        completed.Request.Id, completed.Request.TryNumber, completed.Request.Generation,
                        completed.Request.TargetIp, completed.StatusCode);
                    _completedRequests.Enqueue(completed);
                }
            }
            foreach (string fileId in terminalOffloads.Distinct(StringComparer.Ordinal))
                _terminalOffloadCleanup.Writer.TryWrite(fileId);
        }
    }

    private void QueueOffloadCleanup(string fileId) => _terminalOffloadCleanup.Writer.TryWrite(fileId);

    private async Task RunTerminalOffloadCleanupAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (string first in _terminalOffloadCleanup.Reader.ReadAllAsync(stoppingToken))
            {
                var fileIds = new HashSet<string>(StringComparer.Ordinal) { first };
                while (fileIds.Count < MaximumOffloadCleanupBatchSize &&
                       _terminalOffloadCleanup.Reader.TryRead(out string? fileId))
                {
                    fileIds.Add(fileId);
                }
                await Task.WhenAll(fileIds.Select(CleanupTerminalOffloadAsync)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CleanupTerminalOffloadAsync(string fileId)
    {
        try
        {
            // The callback was committed first, so this dispatching replica can release its
            // local file without racing a retry. Raft metadata and remote copies are left to
            // the convergent orphan cleaner; deleting them here would put cleanup mutations
            // ahead of new queue writes in the strict global FIFO.
            await fileSync.BroadcastFileDeleteAsync(fileId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogUnableToCleanTerminalAsyncOffload(exception, fileId);
        }
    }

    private void CompleteAwaiting202(
        string functionName,
        List<Awaiting202Request> pending,
        IReadOnlyList<QueueRunningReservation> runningReservations)
    {
        if (pending.Count == 0)
            return;
        var runningIds = runningReservations
            .Select(reservation => reservation.Id)
            .ToHashSet(StringComparer.Ordinal);
        for (var index = pending.Count - 1; index >= 0; index--)
        {
            Awaiting202Request item = pending[index];
            if (runningIds.Contains(item.Id))
                continue;
            pending.RemoveAt(index);
            RecordCompletion(functionName, item.TargetIp, item.ActivityId);
        }
    }

    private void RecordCompletion(string functionName, string pod, string activityId)
        => activityTracker.Record(NetworkActivityTracker.EventTypes.RequestEnd,
            functionName, NetworkActivityTracker.Actors.SlimFaas, functionName,
            sourcePod: pod, correlationId: activityId);

    private void UpdateLastCallIfWorkRemains(
        int functionReplicas,
        DispatchProgress progress,
        string functionName,
        int activeRequests,
        int queueLength)
    {
        int counterLimit = functionReplicas == 0 ? 10 : 40;
        if (++progress.Cycles <= counterLimit)
            return;
        progress.Cycles = 0;
        if (queueLength > 0 || activeRequests > 0)
            historyHttpService.SetTickLastCall(functionName, DateTime.UtcNow.Ticks);
    }

    private async Task<bool> FailPreparationAsync(string functionName, string queueElementId, string? proof, bool strict, int status)
    {
        if (proof is not null && admission is not null)
            return await admission.FailPreparationAsync(functionName, queueElementId, status, proof, strict);
        await slimFaasQueue.ListCallbackAsync(
            functionName,
            new ListQueueItemStatus
            {
                Items = [new QueueItemStatus(queueElementId, status)]
            }).ConfigureAwait(false);
        return true;
    }

    private static string? FormatTags(IDictionary<string, string>? tags) =>
        tags is null || tags.Count == 0
            ? null
            : string.Join(", ", tags.Select(pair => $"{pair.Key}={pair.Value}"));

    private async Task ClearLocalTrackingAsync(
        Dictionary<string, Dictionary<string, TrackedHttpRequest>> processingRequests,
        Dictionary<string, List<Awaiting202Request>> awaiting202Requests)
    {
        _supersedingReservations.Clear();
        if (processingRequests.Values.All(active => active.Count == 0) &&
            awaiting202Requests.Values.All(pending => pending.Count == 0))
        {
            return;
        }

        Interlocked.Increment(ref _trackingGeneration);
        foreach (Dictionary<string, TrackedHttpRequest> active in processingRequests.Values)
        {
            foreach (TrackedHttpRequest request in active.Values)
            {
                // A proof-bound response can still be forwarded after failover.
                // Keep observing the backend until its own HTTP deadline.
                if (request.Kind != DispatchKind.Ordinary) continue;
                logger.LogAsyncDeliveryStage("ownership-cancel-request", request.FunctionName, request.Id,
                    request.TryNumber, request.Generation, request.TargetIp, null);
                try
                {
                    request.OwnershipCancelled = true;
                    await request.Cancellation.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                }
                try
                {
                    if (request.OffloadedStream is { } stream) await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                }
            }
            active.Clear();
        }
        foreach (List<Awaiting202Request> pending in awaiting202Requests.Values)
            pending.Clear();
    }

    private static TValue GetOrAdd<TValue>(
        IDictionary<string, TValue> dictionary,
        string key)
        where TValue : new()
    {
        if (!dictionary.TryGetValue(key, out TValue? value))
        {
            value = new TValue();
            dictionary.Add(key, value);
        }
        return value;
    }
}
