using System.Net.Http.Headers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using SlimData;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;
using SlimFaas.Local;
using SlimFaas.Security;
using SlimFaas.WebSocket;

using ZLinq;

namespace SlimFaas.Endpoints;

public class SyncFunction
{
}

public static class SyncFunctionEndpoints
{
    private static readonly string[] s_allHttpMethods = ["GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS"];
    public static void MapSyncFunctionEndpoints(this IEndpointRouteBuilder app)
    {
        // Toutes les routes /function/{functionName}/**
        app.MapMethods("/function/{functionName}/{**functionPath}",
            s_allHttpMethods,
            HandleSyncFunction)
            .WithName("HandleSyncFunction")
            .DisableAntiforgery()
            .AddEndpointFilter<HostPortEndpointFilter>();

        app.MapMethods("/function/{functionName}",
            s_allHttpMethods,
            (string functionName, HttpContext context,
                ILogger<SyncFunction> logger,
                HistoryHttpMemoryService historyHttpService,
                ISendClient sendClient,
                IReplicasService replicasService,
                IJobService jobService,
                IWebSocketSendClient webSocketSendClient,
                IWebSocketFunctionRepository webSocketFunctionRepository,
                NetworkActivityTracker activityTracker) =>
                HandleSyncFunction(functionName, "", context, logger, historyHttpService, sendClient, replicasService, jobService, webSocketSendClient, webSocketFunctionRepository, activityTracker))
            .WithName("HandleSyncFunctionRoot")
            .DisableAntiforgery()
            .AddEndpointFilter<HostPortEndpointFilter>();
    }

    internal static async Task<IResult> HandleSyncFunction(
        string functionName,
        string? functionPath,
        HttpContext context,
        [FromServices] ILogger<SyncFunction> logger,
        [FromServices] HistoryHttpMemoryService historyHttpService,
        [FromServices] ISendClient sendClient,
        [FromServices] IReplicasService replicasService,
        [FromServices] IJobService jobService,
        [FromServices] IWebSocketSendClient webSocketSendClient,
        [FromServices] IWebSocketFunctionRepository webSocketFunctionRepository,
        [FromServices] NetworkActivityTracker activityTracker)
    {
        functionPath ??= "";
        var ct = context.RequestAborted;

        var function = FunctionEndpointsHelpers.SearchFunction(replicasService, functionName);

        // Puis dans les fonctions WebSocket virtuelles
        if (function == null)
        {
            function = webSocketFunctionRepository.GetVirtualDeployments()
                .FirstOrDefault(d => string.Equals(d.Deployment, functionName, StringComparison.OrdinalIgnoreCase));
        }

        if (function is null)
        {
            if (context.RequestServices.GetService<IWebSocketClusterDirectory>() is { } directory)
            {
                await directory.RefreshAsync(ct);
                function = webSocketFunctionRepository.GetVirtualDeployments()
                    .FirstOrDefault(deployment => deployment.Deployment.Equals(functionName, StringComparison.OrdinalIgnoreCase));
            }
        }
        if (function is null)
        {
            logger.LogNotFound404(functionName);
            return Results.NotFound();
        }

        var visibility = FunctionEndpointsHelpers.GetFunctionVisibility(logger, function, functionPath);
        if (visibility != FunctionVisibility.Public &&
            !(FunctionListeners.AllowsPrivateInvocation(context) ??
              FunctionEndpointsHelpers.MessageComeFromNamespaceInternal(logger, context, replicasService, jobService)))
        {
            logger.LogPrivateInvocationDenied(functionName);
            return FunctionListeners.Denied(context);
        }

        var activityCaller = FunctionEndpointsHelpers.ResolveNetworkActivityCaller(
            context,
            jobService,
            FunctionEndpointsHelpers.HasLocalWorkloadIdentity(context)
                ? FunctionEndpointsHelpers.GetLocalWorkloadToken(context)
                : string.Empty, replicasService);
        HttpAdmission? admission = null;
        DispatchLease? lease = null;
        bool consumed = false;
        var requestInId = activityTracker.Record(
            NetworkActivityTracker.EventTypes.RequestIn,
            activityCaller.Actor,
            NetworkActivityTracker.Actors.SlimFaas,
            sourcePod: activityCaller.SourcePod);

        try
        {
            // ── Fonction virtuelle WebSocket → streaming binaire ──
            if (function.Namespace == "websocket-virtual")
            {
                functionName = function.Deployment;
                var wsResult = await HandleSyncFunctionViaWebSocket(
                    functionName, functionPath, context, logger, historyHttpService, webSocketSendClient, activityCaller.SourcePod, requestInId, ct);
                return wsResult;
            }

            // ── Fonction HTTP classique ──
            historyHttpService.BeginActiveCall(functionName);
            SlimFaasSyncConfiguration syncConfiguration = function.Configuration.DefaultSync with
            {
                Transport = function.Configuration.HttpTransport
            };

            // Signal that SlimFaas is waiting for a pod to start (for UI visualization)
            bool functionWasReady = IsFunctionReady(function);
            if (!functionWasReady)
            {
                activityTracker.Record(
                    NetworkActivityTracker.EventTypes.RequestWaiting,
                    NetworkActivityTracker.Actors.SlimFaas,
                    functionName,
                    sourcePod: activityCaller.SourcePod, correlationId: requestInId);
            }

            if (function.Admission is not null)
            {
                admission = context.RequestServices.GetRequiredService<HttpAdmission>();
                lease = await admission.EnterAsync(function, ct);
                if (lease.Error != 0) return Results.StatusCode(lease.Error);
            }
            else
            {
                // Both readiness and discovery can outlive an admission change.
                var clock = context.RequestServices?.GetService<TimeProvider>() ?? TimeProvider.System;
                var deadline = new QueueDispatchDeadline(clock, TimeSpan.FromSeconds(syncConfiguration.HttpTimeout).Ticks,
                    clock.GetTimestamp());
                if (!functionWasReady)
                {
                    function = await WaitForAnyPodStartedAsync(logger, context, replicasService, functionName, deadline);
                    if (function is null || function.Admission is { Sync.Mode: not AdmissionMode.Default })
                        return Results.StatusCode(503);
                }
                admission = context.RequestServices?.GetService<HttpAdmission>();
                lease = DispatchLease.Default(functionName, replicasService, admission, deadline, track: false);
            }

            if (!functionWasReady)
            {
                activityTracker.Record(
                    NetworkActivityTracker.EventTypes.RequestStarted,
                    NetworkActivityTracker.Actors.SlimFaas,
                    functionName,
                    sourcePod: activityCaller.SourcePod, correlationId: requestInId);
            }

            HttpResponseMessage response;
            for (int selection = 0; ; selection++)
            {
                ct.ThrowIfCancellationRequested();
                context.Features.Set(lease);
                var proxy = lease.BaseUrl is null ? new Proxy(replicasService, functionName, function) : null;
                try
                {
                    response = await sendClient.SendHttpRequestSync(
                        context, functionName, functionPath, context.Request.QueryString.ToUriComponent(),
                        syncConfiguration, lease.BaseUrl, proxy, NetworkActivityTracker.Actors.SlimFaas,
                        activityCaller.SourcePod, requestInId).ConfigureAwait(false);
                    break;
                }
                catch (DispatchInvalidatedException) when (selection == 0 && admission is not null &&
                    function.Admission?.Sync.Mode == AdmissionMode.Local && !context.Response.HasStarted &&
                    lease is { TransportStarted: false, Uid: not null, Reservation: null } &&
                    lease.Deadline?.Started is long started)
                {
                    // Discovery invalidated an unsent local target. Release it before waiting
                    // again, preserving the original monotonic deadline and the unread body.
                    var previous = lease;
                    lease = null;
                    context.Features.Set<DispatchLease>(null);
                    await admission.FinishAsync(functionName, previous, false);
                    ct.ThrowIfCancellationRequested();
                    AdmissionTelemetry.Reselections.Add(1);
                    lease = await admission.EnterAsync(function, ct, started);
                    if (lease.Error != 0) return Results.StatusCode(lease.Error);
                }
            }

            using var responseMessage = response;
            context.Response.StatusCode = (int)responseMessage.StatusCode;
            CopyFromTargetResponseHeaders(context, responseMessage);

            await context.Response.StartAsync(ct).ConfigureAwait(false);
            var stream = await responseMessage.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await stream.CopyToAsync(context.Response.Body, ct).ConfigureAwait(false);
            consumed = true;

            return Results.Empty;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogRequestAbortedByClientFor(functionName);
            return EndFailedResponse(context, 499);
        }
        catch (Exception ex)
        {
            logger.LogUnhandledSyncErrorFor(ex, functionName);
            return EndFailedResponse(context, 503);
        }
        finally
        {
            if (lease is not null && admission is not null)
                await admission.FinishAsync(functionName, lease, lease.TransportStarted && !consumed);
            if (function?.Namespace != "websocket-virtual")
            {
                historyHttpService.EndActiveCall(functionName);
            }

            activityTracker.Record(
                NetworkActivityTracker.EventTypes.RequestEnd,
                activityCaller.Actor,
                NetworkActivityTracker.Actors.SlimFaas,
                sourcePod: activityCaller.SourcePod,
                correlationId: requestInId);
        }
    }

    private static IResult EndFailedResponse(HttpContext context, int statusCode)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.Clear();
            return Results.StatusCode(statusCode);
        }

        // Kestrel aborts just this request stream on HTTP/2. A new status or a clean EOF
        // would misrepresent a truncated response as a complete one.
        context.Abort();
        return Results.Empty;
    }

    private static bool IsFunctionReady(DeploymentInformation f) =>
        (f?.Pods?.Any(p => p?.Ready == true) ?? false) && f?.EndpointReady == true;

    /// <summary>
    /// Gère une requête sync vers une fonction virtuelle WebSocket en mode streaming binaire.
    /// </summary>
    private static async Task<IResult> HandleSyncFunctionViaWebSocket(
        string functionName,
        string functionPath,
        HttpContext context,
        ILogger logger,
        HistoryHttpMemoryService historyHttpService,
        IWebSocketSendClient webSocketSendClient,
        string? activitySourcePod,
        string activityCorrelationId,
        CancellationToken ct)
    {
        historyHttpService.SetTickLastCall(functionName, DateTime.UtcNow.Ticks);

        var headers = context.Request.Headers.AsValueEnumerable()
            .ToDictionary(static h => h.Key,
                static h => h.Value.AsValueEnumerable().Where(static v => v != null).Select(static v => v!).ToArray());

        var method = context.Request.Method;
        Stream bodyStream = context.Request.Body;

        try
        {
            var (statusCode, responseHeaders, bodyChunks, waitForEnd) =
                await webSocketSendClient.SendSyncRequestStreamAsync(
                    functionName,
                    method,
                    functionPath,
                    context.Request.QueryString.ToUriComponent(),
                    headers,
                    bodyStream,
                    activitySourcePod, activityCorrelationId,
                    ct);

            // Écrire la réponse HTTP
            context.Response.StatusCode = statusCode;

            foreach (var (key, values) in WebSocketPeerHeaders.Filter(responseHeaders))
            {
                context.Response.Headers[key] = values;
            }
            context.Response.Headers.Remove("transfer-encoding");

            // Stream les chunks de réponse vers le body HTTP
            await foreach (var chunk in bodyChunks.ReadAllAsync(ct))
            {
                await context.Response.Body.WriteAsync(chunk, ct);
                await context.Response.Body.FlushAsync(ct);

                historyHttpService.SetTickLastCall(functionName, DateTime.UtcNow.Ticks);
            }

            await waitForEnd();
            historyHttpService.SetTickLastCall(functionName, DateTime.UtcNow.Ticks);

            return Results.Empty;
        }
        catch (InvalidOperationException ex)
        {
            logger.LogNoWebSocketClientAvailableFor(ex, functionName);
            if (!context.Response.HasStarted)
            {
                return Results.StatusCode(503);
            }
            context.Abort();
            return Results.Empty;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogRequestAbortedByClientFor2(functionName);
            if (!context.Response.HasStarted)
            {
                return Results.StatusCode(499);
            }
            context.Abort();
            return Results.Empty;
        }
        catch (OperationCanceledException exception)
        {
            logger.LogWebSocketRelayFailed(exception, functionName);
            if (!context.Response.HasStarted) return Results.StatusCode(504);
            context.Abort();
            return Results.Empty;
        }
        catch (Exception exception) when (exception is IOException or System.Net.WebSockets.WebSocketException)
        {
            logger.LogWebSocketRelayFailed(exception, functionName);
            if (!context.Response.HasStarted) return Results.StatusCode(503);
            context.Abort();
            return Results.Empty;
        }
    }

    private static async Task<DeploymentInformation?> WaitForAnyPodStartedAsync(
        ILogger logger,
        HttpContext context,
        IReplicasService replicasService,
        string functionName,
        QueueDispatchDeadline deadline)
    {
        DeploymentInformation? function = null;
        var basePoll = TimeSpan.FromMilliseconds(100);

        try
        {
            while (true)
            {
                function = FunctionEndpointsHelpers.SearchFunction(replicasService, functionName);
                if (function is null) return null;

                if (IsFunctionReady(function))
                {
                    logger.LogWaitForAnyPodStartedAsyncIsReadyEndpointReady(functionName, function.EndpointReady);
                    return function;
                }

                foreach (var pod in function.Pods ?? Enumerable.Empty<PodInformation>())
                {
                    logger.LogPodReadyIP(pod.Name, pod.Ready, pod.Ip);
                }

                var remaining = deadline.Remaining;
                if (remaining <= TimeSpan.Zero)
                {
                    logger.LogWaitForAnyPodStartedAsyncTimeoutAtteintPour(TimeSpan.FromTicks(deadline.Ticks).TotalSeconds, functionName);
                    return function;
                }

                if (context.RequestAborted.IsCancellationRequested) return function;

                var delay = remaining <= basePoll ? remaining : basePoll;
                await Task.Delay(delay, deadline.Clock, context.RequestAborted);
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogWaitForAnyPodStartedAsyncAnnulPour(functionName);
            return function;
        }
    }

    private static void CopyFromTargetResponseHeaders(HttpContext context, HttpResponseMessage responseMessage)
    {
        HashSet<string>? connection = ProxyHeaders.ConnectionTokens(responseMessage.Headers.Connection);
        CopyHeaders(responseMessage.Headers);
        CopyHeaders(responseMessage.Content.Headers);

        void CopyHeaders(HttpHeaders source)
        {
            foreach ((string name, IEnumerable<string> values) in source)
            {
                if (!ProxyHeaders.Forward(name, connection)) continue;
                context.Response.Headers[name] = ToStringValues(values);
            }
        }
    }

    private static StringValues ToStringValues(IEnumerable<string> values)
    {
        // HttpHeaders enumeration already yields string[] instances: reuse them without copying.
        if (values is string[] array)
        {
            return array.Length == 1 ? new StringValues(array[0]) : new StringValues(array);
        }

        using IEnumerator<string> enumerator = values.GetEnumerator();
        if (!enumerator.MoveNext())
        {
            return StringValues.Empty;
        }

        string first = enumerator.Current;
        if (!enumerator.MoveNext())
        {
            return new StringValues(first);
        }

        var list = new List<string> { first, enumerator.Current };
        while (enumerator.MoveNext())
        {
            list.Add(enumerator.Current);
        }

        return new StringValues(list.ToArray());
    }
}
