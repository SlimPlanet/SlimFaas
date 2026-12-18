using System.Globalization;
using System.Text.Json;
using DotNext;
using MemoryPack;
using Microsoft.Extensions.Options;
using SlimData;
using SlimData.Commands;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using SlimFaas.Database;
using SlimFaas.WebSocket;
using ZLinq;

namespace SlimFaas.Streams;

public sealed class StreamDispatcher(IStreamService service, ISupplier<SlimDataPayload> state,
    IReplicasService replicas, IMasterService master, ISlimDataStatus status, ISendClient sender,
    WebSocketConnectionRegistry registry, IOptions<SlimFaasOptions> options, INamespaceProvider namespaceProvider,
    ILogger<StreamDispatcher> logger, StreamDemandStore demand) : BackgroundService
{
    private readonly Dictionary<string, string> _configuration = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _requests = new(StringComparer.Ordinal);
    private readonly string _owner = Guid.NewGuid().ToString("N");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await status.WaitForReadyAsync().ConfigureAwait(false);
        demand.SetReader(state.Invoke);
        long observed = demand.Changed.Version;
        try
        {
            do
            {
                try
                {
                    foreach (string key in _requests.AsValueEnumerable().Where(static item => item.Value.IsCompleted)
                                 .Select(static item => item.Key).ToArray())
                    {
                        var request = _requests[key];
                        _requests.Remove(key);
                        await request.ConfigureAwait(false);
                    }
                    if (master.IsMaster)
                        await ConfigureAsync(stoppingToken).ConfigureAwait(false);
                    else _configuration.Clear();
                    var payload = state.Invoke();
                    foreach (var definition in DurableStreamStore.Definitions(payload))
                    {
                        if (master.IsMaster && NeedsSweep(payload, definition))
                            await service.MutateAsync(new() { Action = DurableStreamAction.Sweep, Stream = definition.Name }, stoppingToken).ConfigureAwait(false);
                        foreach (var subscription in DurableStreamStore.Subscriptions(payload, definition.Name).Where(item => item.Active))
                        {
                            var function = service.Function(subscription.Function);
                            if (master.IsMaster)
                                await RetireMissingAsync(payload, definition, subscription, function, stoppingToken).ConfigureAwait(false);
                            if (function is null || (function.PodType != PodType.WebSocket && !master.IsMaster))
                                continue;
                            await DispatchAsync(definition, function, stoppingToken).ConfigureAwait(false);
                        }
                    }
                    foreach (string name in registry.GetRegisteredFunctionNames())
                        foreach (var connection in registry.GetConnections(name))
                            foreach (string element in connection.StreamRequests.Keys)
                                if (DurableStreamStore.Attempt(state.Invoke(), element)?.State is not ("Running" or "WaitingForCallback") &&
                                    connection.StreamRequests.TryRemove(element, out var reserved) && reserved == 1)
                                    connection.ReleaseRequest();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception) { logger.LogStreamDispatcherFailed(exception); }
                // Remote commits, discovery and lease expiry also need a bounded fallback.
                observed = await demand.Changed.WaitForChangeAsync(observed, TimeSpan.FromMilliseconds(250), stoppingToken)
                    .ConfigureAwait(false);
            } while (!stoppingToken.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(_requests.Values).ConfigureAwait(false); }
    }

    private async Task ConfigureAsync(CancellationToken cancellationToken)
    {
        foreach (var function in replicas.Deployments.Functions)
        {
            string signature = string.Join(',', (function.SubscribeStreams ?? []).Select(item => item.Visibility + ":" + item.Name + ":" + item.DeliveryMode)) +
                FormattableString.Invariant($";{function.StreamMaxAgeSeconds};{function.StreamMaxLength};{function.NumberParallelRequest};{function.NumberParallelRequestPerPod};{function.Visibility}");
            if (_configuration.GetValueOrDefault(function.Deployment) == signature)
                continue;
            string? error = await StreamConfiguration.ApplyAsync(service, function, null, cancellationToken).ConfigureAwait(false);
            if (error is not null)
                logger.LogStreamConfigurationRejected(string.Join(',', (function.SubscribeStreams ?? []).Select(item => item.Name)), function.Deployment, error);
            else
                _configuration[function.Deployment] = signature;
        }
    }

    private static bool NeedsSweep(SlimDataPayload payload, DurableStreamDefinition definition)
    {
        long now = DateTime.UtcNow.Ticks;
        return DurableStreamStore.AgeExpired(payload, definition, now) ||
            DurableStreamStore.ActiveAttempts(payload, definition.Name).Any(delivery => delivery.DeadlineTicks <= now);
    }

    private static string Identity(PodInformation pod) => pod.Uid ?? Proxy.RoutingTarget(pod);

    private async Task RetireMissingAsync(SlimDataPayload payload, DurableStreamDefinition definition,
        DurableStreamSubscription subscription, DeploymentInformation? function, CancellationToken cancellationToken)
    {
        bool webSocket = subscription.ConfigurationFingerprint.Length != 0;
        var snapshot = replicas.Deployments;
        if (!webSocket && function is null && snapshot.PresentReplicaIds is null) return;
        HashSet<string>? present = null;
        foreach (var delivery in DurableStreamStore.Deliveries(payload, definition.Name, subscription.Function))
        {
            if (delivery.State != "Distributing" || delivery.Targets is null ||
                (!webSocket && snapshot.ObservedAtTicks < delivery.StartedTicks)) continue;
            present ??= webSocket
                ? WebSocketDirectoryStore.Connections(payload, DateTime.UtcNow.Ticks)
                    .Where(c => c.Function == subscription.Function).Select(c => c.Id).ToHashSet(StringComparer.Ordinal)
                : snapshot.PresentReplicaIds ?? function!.Pods.Where(p => p.AppFailureReason != "ProcessExited")
                    .Select(Identity).ToHashSet(StringComparer.Ordinal);
            var missing = delivery.Targets.Where(t => t.State is not ("Acknowledged" or "Removed") &&
                    (delivery.DeliveryMode == StreamDeliveryMode.BroadcastAll || t.State == "Pending") && !present.Contains(t.Id))
                .Select(t => t.Id).ToArray();
            if (missing.Length == 0) continue;
            await service.MutateAsync(new()
            {
                Action = DurableStreamAction.Retire, Stream = definition.Name, ExpectedGeneration = definition.Generation,
                Function = subscription.Function, MessageId = delivery.MessageId, TargetIds = missing, WebSocket = webSocket
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task DispatchAsync(DurableStreamDefinition definition, DeploymentInformation function, CancellationToken cancellationToken)
    {
        var payload = state.Invoke();
        var subscription = DurableStreamStore.Subscription(payload, definition.Name, function.Deployment);
        if (subscription is null) return;
        if (function.DependsOn?.Any(dependency => service.Function(dependency)?.Pods.Any(pod => pod.Ready == true) != true) == true)
            return;
        var pending = DurableStreamStore.Deliveries(payload, definition.Name, function.Deployment).ToArray();
        long now = DateTime.UtcNow.Ticks;
        if (subscription.NextSequence > definition.Tail &&
            !pending.Any(item => item.State == "Distributing" || item.State == "RetryScheduled" && item.RetryAtTicks <= now))
            return;
        SlimFaasDefaultConfiguration retry = function.Configuration.DefaultAsync with { Transport = function.Configuration.HttpTransport };
        var localConnections = function.PodType == PodType.WebSocket
            ? registry.GetConnections(function.Deployment).AsValueEnumerable()
                .Select(static connection => connection.ConnectionId).ToHashSet(StringComparer.Ordinal)
            : null;
        var runningByReplica = DurableStreamStore.RunningByReplica(payload, function.Deployment);
        var ready = function.Pods.Where(pod => pod.Ready == true && !pod.IsTerminating && !string.IsNullOrEmpty(pod.Ip))
            .DistinctBy(Identity, StringComparer.Ordinal).ToArray();
        var targetIds = ready.Select(Identity).ToArray();
        var eligible = localConnections is null ? ready : ready.Where(pod => localConnections.Contains(pod.Ip)).ToArray();
        if (eligible.Length == 0) return;
        // The committed cursor advances with new messages, even when each delivery finishes before the next append.
        // Rotate ties only. A less busy replica still takes precedence.
        int start = subscription.DeliveryMode == StreamDeliveryMode.Single
            ? (int)((subscription.NextSequence - 1) % eligible.Length) : 0;
        var candidates = ValueEnumerable.Range(0, eligible.Length)
            .OrderBy(i => runningByReplica.GetValueOrDefault(Proxy.RoutingTarget(eligible[i])))
            .ThenBy(i => i < start ? i + eligible.Length : i)
            .Select(i => eligible[i]).ToArray();
        foreach (var pod in candidates)
        {
            var latest = state.Invoke();
            var current = DurableStreamStore.Subscription(latest, definition.Name, function.Deployment);
            if (current?.Generation != subscription.Generation || !current.Active) return;
            string targetId = Identity(pod);
            var due = DurableStreamStore.Deliveries(latest, definition.Name, function.Deployment)
                .Where(item => DurableStreamStore.HasWork(item, targetId, now))
                .MinBy(item => item.MessageId, StringComparer.Ordinal);
            if (current.NextSequence > definition.Tail && due is null) continue;
            bool startRound = due is null
                ? current.DeliveryMode != StreamDeliveryMode.Single || current.PreviousModes is not null
                : due.DeliveryMode != StreamDeliveryMode.Single && due.State == "RetryScheduled";
            if (!DurableStreamStore.CanReserve(latest, function.Deployment, Proxy.RoutingTarget(pod),
                function.NumberParallelRequest, function.NumberParallelRequestPerPod, now)) continue;
            var connection = function.PodType == PodType.WebSocket
                ? registry.GetConnections(function.Deployment).FirstOrDefault(item => item.ConnectionId == pod.Ip)
                : null;
            if (function.PodType == PodType.WebSocket &&
                (connection is null || !connection.TryReserveRequest(function.NumberParallelRequestPerPod)))
                continue;
            bool transferred = false;
            try
            {
                var result = await service.MutateAsync(new()
                {
                    Action = DurableStreamAction.Reserve, Stream = definition.Name, Function = function.Deployment,
                    ExpectedGeneration = definition.Generation, TargetId = targetId, WebSocket = connection is not null,
                    TargetIds = connection is null && startRound ? targetIds : null,
                    Owner = _owner, Replica = Proxy.RoutingTarget(pod), MaximumParallel = function.NumberParallelRequest,
                    MaximumPerReplica = function.NumberParallelRequestPerPod, TimeoutSeconds = retry.HttpTimeout,
                    Retries = retry.TimeoutRetries.ToArray(), RetryStatuses = retry.HttpStatusRetries.ToArray()
                }, cancellationToken).ConfigureAwait(false);
                if (result.Delivery is not { } delivery) continue;
                var committed = state.Invoke();
                if (DurableStreamStore.Attempt(committed, delivery.ElementId) is null)
                    committed = await service.ReadAsync(cancellationToken).ConfigureAwait(false);
                var value = DurableStreamStore.Body(committed, definition.Name, delivery.MessageId);
                if (value.IsEmpty)
                {
                    await CompleteAsync(delivery, 410, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var request = MemoryPackSerializer.Deserialize<CustomRequest>(value.Span) with { FunctionName = function.Deployment };
                request.Headers.RemoveAll(header => header.Key.StartsWith("SlimFaas-", StringComparison.OrdinalIgnoreCase));
                request.Headers.Add(new(SlimQueuesWorker.SlimfaasElementId, [delivery.ElementId]));
                request.Headers.Add(new(SlimQueuesWorker.SlimfaasTryNumber, [delivery.Attempt.ToString(CultureInfo.InvariantCulture)]));
                request.Headers.Add(new(SlimQueuesWorker.SlimfaasLastTry, [(delivery.Attempt > delivery.Retries.Length).ToString()]));
                StreamPublisher.Forward(request, DurableStreamStore.Publication(committed, definition.Name, delivery.MessageId));
                request.Headers.Add(new("SlimFaas-Stream-Delivery-Mode", [delivery.DeliveryMode.ToString()]));
                request.Headers.Add(new("SlimFaas-Stream-Name", [definition.Name]));
                request.Headers.Add(new("SlimFaas-Stream-Message-Id", [delivery.MessageId]));
                if (function.PodType == PodType.WebSocket)
                {
                    connection!.StreamRequests[delivery.ElementId] = 1;
                    transferred = true;
                    await SendWebSocketAsync(delivery, request, connection, cancellationToken).ConfigureAwait(false);
                }
                else
                    _requests.Add(delivery.ElementId, SendHttpAsync(delivery, request, pod, retry, cancellationToken));
            }
            finally
            {
                if (connection is not null && !transferred) connection.ReleaseRequest();
            }
        }
    }

    private async Task SendWebSocketAsync(DurableStreamDelivery delivery, CustomRequest request,
        WebSocketClientConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await connection.SendAsync(new()
            {
                Type = WebSocketMessageType.AsyncRequest, CorrelationId = delivery.ElementId,
                Payload = JsonSerializer.SerializeToElement(new AsyncRequestPayload
                {
                    ElementId = delivery.ElementId, Method = "POST", Path = request.Path, Query = request.Query,
                    Headers = request.Headers.AsValueEnumerable().ToDictionary(static header => header.Key,
                        static header => header.Values.AsValueEnumerable().Select(static value => value ?? "").ToArray()),
                    Body = request.Body is null ? null : Convert.ToBase64String(request.Body),
                    TryNumber = delivery.Attempt, IsLastTry = delivery.Attempt > delivery.Retries.Length,
                    StreamName = delivery.Stream, MessageId = delivery.MessageId, DeliveryMode = delivery.DeliveryMode.ToString()
                }, AppJsonContext.Default.AsyncRequestPayload)
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogStreamDispatcherFailed(exception);
            if (connection.StreamRequests.TryRemove(delivery.ElementId, out var reserved) && reserved == 1)
                connection.ReleaseRequest();
            await CompleteAsync(delivery, 503, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendHttpAsync(DurableStreamDelivery delivery, CustomRequest request, PodInformation pod,
        SlimFaasDefaultConfiguration retry, CancellationToken cancellationToken)
    {
        int code;
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var response = await sender.SendStreamHttpRequestAsync(request,
                retry with { HttpTimeout = delivery.TimeoutSeconds, TimeoutRetries = [], HttpStatusRetries = [] },
                baseUrl: SlimDataEndpoint.Get(pod, options.Value.BaseFunctionPodUrl, namespaceProvider.CurrentNamespace),
                cancellationToken: cancellation, reservedPodIp: pod.Ip).ConfigureAwait(false);
            code = (int)response.StatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        catch (OperationCanceledException) { code = 504; }
        catch (HttpRequestException exception) { logger.LogStreamDispatcherFailed(exception); code = 503; }
        await CompleteAsync(delivery, code, cancellationToken).ConfigureAwait(false);
    }

    private Task<DurableStreamMutationResult> CompleteAsync(DurableStreamDelivery delivery, int code, CancellationToken cancellationToken) =>
        service.MutateAsync(new()
        {
            Action = DurableStreamAction.Complete, Stream = delivery.Stream, Function = delivery.Function,
            ElementId = delivery.ElementId, StatusCode = code
        }, cancellationToken);
}
