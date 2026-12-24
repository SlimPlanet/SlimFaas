using System.Buffers;
using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using SlimData;
using SlimFaas.Endpoints;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

using System.Globalization;
using ZLinq;

namespace SlimFaas;

public interface ISendClient
{
    Task<HttpResponseMessage> SendHttpRequestAsync(CustomRequest customRequest, SlimFaasDefaultConfiguration slimFaasDefaultConfiguration, string? baseUrl = null, CancellationTokenSource? cancellationToken = null, IProxy? proxy = null, string? reservedPodIp = null, string? activitySource = null, string? activitySourcePod = null, Stream? bodyOverrideStream = null, string? activityQueueName = null, string? activityCorrelationId = null);
    Task<HttpResponseMessage> SendStreamHttpRequestAsync(CustomRequest request, SlimFaasDefaultConfiguration configuration,
        string baseUrl, CancellationTokenSource cancellationToken, string reservedPodIp) =>
        SendHttpRequestAsync(request, configuration, baseUrl, cancellationToken, reservedPodIp: reservedPodIp);

    Task<HttpResponseMessage> SendHttpRequestSync(HttpContext httpContext, string functionName, string functionPath,
        string functionQuery, SlimFaasSyncConfiguration slimFaasSyncConfiguration, string? baseUrl = null, IProxy? proxy = null, string? activitySource = null, string? activitySourcePod = null, string? activityCorrelationId = null);
}

internal sealed class HttpPreparationException : Exception
{
    internal bool Expired { get; init; }
    public HttpPreparationException() { }
    public HttpPreparationException(string message) : base(message) { }
    public HttpPreparationException(string message, Exception innerException) : base(message, innerException) { }
}

public class SendClient(HttpClient httpClient, ILogger<SendClient> logger, IOptions<SlimFaasOptions> slimFaasOptions, INamespaceProvider namespaceProvider, NetworkActivityTracker activityTracker) : ISendClient
{
    internal const string HttpClientName = "SlimFaas.Functions";
    private readonly string _baseFunctionUrl = slimFaasOptions.Value.BaseFunctionUrl;
    private readonly string _namespaceSlimFaas = namespaceProvider.CurrentNamespace;

    public Task<HttpResponseMessage> SendStreamHttpRequestAsync(CustomRequest request, SlimFaasDefaultConfiguration configuration,
        string baseUrl, CancellationTokenSource cancellationToken, string reservedPodIp) =>
        SendHttpRequestCoreAsync(request, configuration, baseUrl, cancellationToken, reservedPodIp: reservedPodIp, trackActivity: false);

    public Task<HttpResponseMessage> SendHttpRequestAsync(CustomRequest customRequest,
        SlimFaasDefaultConfiguration slimFaasDefaultConfiguration, string? baseUrl = null, CancellationTokenSource? cancellationToken = null, IProxy? proxy = null, string? reservedPodIp = null, string? activitySource = null, string? activitySourcePod = null, Stream? bodyOverrideStream = null, string? activityQueueName = null, string? activityCorrelationId = null) =>
        SendHttpRequestCoreAsync(customRequest, slimFaasDefaultConfiguration, baseUrl, cancellationToken, proxy, reservedPodIp,
            activitySource, activitySourcePod, bodyOverrideStream, activityQueueName, activityCorrelationId);

    private async Task<HttpResponseMessage> SendHttpRequestCoreAsync(CustomRequest customRequest,
        SlimFaasDefaultConfiguration slimFaasDefaultConfiguration, string? baseUrl = null, CancellationTokenSource? cancellationToken = null, IProxy? proxy = null, string? reservedPodIp = null, string? activitySource = null, string? activitySourcePod = null, Stream? bodyOverrideStream = null, string? activityQueueName = null, string? activityCorrelationId = null, bool trackActivity = true)
    {
        string source = string.IsNullOrWhiteSpace(activitySource)
            ? NetworkActivityTracker.Actors.SlimFaas
            : activitySource;
        var dequeueId = !trackActivity || activityQueueName is null ? null : activityCorrelationId ?? activityTracker.Record(
            NetworkActivityTracker.EventTypes.Dequeue, NetworkActivityTracker.Actors.SlimFaas,
            customRequest.FunctionName, activityQueueName, targetPod: reservedPodIp);
        var requestOutId = !trackActivity ? null : activityTracker.Record(NetworkActivityTracker.EventTypes.RequestOut, source, customRequest.FunctionName,
            activityQueueName, sourcePod: activitySourcePod, targetPod: reservedPodIp, correlationId: dequeueId ?? activityCorrelationId);
        int transportEntries = 0;
        string elementId = logger.IsEnabled(LogLevel.Trace) ? QueueElementId(customRequest) : string.Empty;

        try
        {
            string functionUrl = baseUrl ?? _baseFunctionUrl;
            string customRequestFunctionName = customRequest.FunctionName;
            string customRequestPath = customRequest.Path;
            string customRequestQuery = customRequest.Query;
            logger.LogStartSendingSyncRequestTo(customRequestFunctionName, customRequestPath, customRequestQuery);

            using var localCancellationToken = new CancellationTokenSource(
                TimeSpan.FromSeconds(slimFaasDefaultConfiguration.HttpTimeout));

            using var linkedTokenSource = cancellationToken is not null ? CancellationTokenSource.CreateLinkedTokenSource(localCancellationToken.Token, cancellationToken.Token) : null;
            var finalToken = linkedTokenSource?.Token ?? localCancellationToken.Token;

            // The queue owns retries. A synthetic HTTP 500 would hide a lost transport response.
            if (slimFaasDefaultConfiguration.RequireDeliveryOutcome)
                return await SendOnceAsync().ConfigureAwait(false);
            return await Retry.DoRequestAsync(SendOnceAsync, logger, slimFaasDefaultConfiguration.TimeoutRetries,
                slimFaasDefaultConfiguration.HttpStatusRetries).ConfigureAwait(false);

            async Task<HttpResponseMessage> SendOnceAsync()
            {
                string targetUrl = await ComputeTargetUrlAsync(functionUrl, customRequestFunctionName, customRequestPath, customRequestQuery, _namespaceSlimFaas, proxy, reservedPodIp);
                logger.LogSendingAsyncRequestTo(targetUrl);
                if (bodyOverrideStream?.CanSeek == true)
                    bodyOverrideStream.Position = 0;

                using HttpRequestMessage targetRequestMessage =
                    CreateTargetMessage(customRequest, new Uri(targetUrl), bodyOverrideStream);
                slimFaasDefaultConfiguration.Transport.Apply(targetRequestMessage, customRequestFunctionName);
                if (slimFaasDefaultConfiguration.DispatchDeadline is { } deadline)
                {
                    deadline.Check();
                    targetRequestMessage.Options.Set(QueueDispatchDeadline.Option, deadline);
                }
                transportEntries++;
                logger.LogAsyncTransportStage("enter-transport", customRequestFunctionName, elementId,
                    transportEntries, reservedPodIp, targetUrl, null);
                HttpResponseMessage response;
                try
                {
                    response = await httpClient.SendAsync(targetRequestMessage,
                        HttpCompletionOption.ResponseHeadersRead,
                        finalToken);
                }
                catch
                {
                    if (targetRequestMessage.Options.TryGetValue(H2cNegotiationHandler.FailedBeforeSend, out bool unsent) && unsent)
                    {
                        transportEntries--;
                        throw;
                    }
                    logger.LogAsyncTransportStage("transport-outcome-unknown", customRequestFunctionName, elementId,
                        transportEntries, reservedPodIp, targetUrl, null);
                    throw;
                }
                logger.LogAsyncTransportStage("response-headers", customRequestFunctionName, elementId,
                    transportEntries, reservedPodIp, targetUrl, (int)response.StatusCode);
                return response;
            }
        }
        catch (Exception e)
        {
            logger.LogAsyncTransportStage(transportEntries == 0 ? "failed-before-transport" : "send-operation-failed",
                customRequest.FunctionName, elementId, transportEntries, reservedPodIp, null, null);
            logger.LogErrorInSendHttpRequestAsyncToTo(e, customRequest.FunctionName, customRequest.Path);
            if (transportEntries == 0 && slimFaasDefaultConfiguration.DispatchDeadline is { } deadline &&
                (e is TimeoutException or DispatchInvalidatedException || deadline.Remaining <= TimeSpan.Zero))
                throw new HttpPreparationException("Queue attempt expired before dispatch.", e) { Expired = true };
            if (transportEntries == 0 && slimFaasDefaultConfiguration.RequireDeliveryOutcome)
                throw new HttpPreparationException("HTTP dispatch failed before transport.", e);
            throw;
        }
        finally
        {
            if (trackActivity) activityTracker.Record(NetworkActivityTracker.EventTypes.RequestEnd, source, customRequest.FunctionName,
                queueName: activityQueueName, sourcePod: activitySourcePod, targetPod: reservedPodIp, correlationId: requestOutId);
        }
    }

    private static string QueueElementId(CustomRequest request)
    {
        foreach (CustomHeader header in request.Headers)
        {
            if (string.Equals(header.Key, SlimQueuesWorker.SlimfaasElementId, StringComparison.OrdinalIgnoreCase) &&
                header.Values.Length > 0)
                return header.Values[0] ?? string.Empty;
        }
        return string.Empty;
    }

    public async Task<HttpResponseMessage> SendHttpRequestSync(
        HttpContext httpContext,
        string functionName,
        string functionPath,
        string functionQuery,
        SlimFaasSyncConfiguration slimFaasSyncConfiguration,
        string? baseUrl = null,
        IProxy? proxy = null,
        string? activitySource = null,
        string? activitySourcePod = null, string? activityCorrelationId = null)
    {
        string source = string.IsNullOrWhiteSpace(activitySource)
            ? NetworkActivityTracker.Actors.SlimFaas
            : activitySource;

        string? reservedSyncIp = null;
        string? activityTargetPod = null;
        string? requestOutId = null;
        var releaseReservedSyncIpOnError = true;

        try
        {
            logger.LogStartSendingSyncRequestTo2(functionName, functionPath, functionQuery);

            using var localCancellationToken = new CancellationTokenSource(
                TimeSpan.FromSeconds(slimFaasSyncConfiguration.HttpTimeout));

            var cancellationToken = httpContext.RequestAborted;
            using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(
                localCancellationToken.Token, cancellationToken);

            var finalToken = linkedTokenSource.Token;

            string functionUrl = baseUrl ?? _baseFunctionUrl;
            string targetUrl;
            if (functionUrl.Contains("{pod_ip}", StringComparison.Ordinal) && proxy != null)
            {
                const int maxAttempts = 10;
                IList<int>? ports = null;
                string? resolvedPodIp = null;
                string? endpointUrl = null;

                for (var attempt = 0; attempt < maxAttempts; attempt++)
                {
                    if (proxy is Proxy slimFaasProxy &&
                        slimFaasProxy.TryAcquireNextTargetForSync(out SyncTargetReservation reservation))
                    {
                        reservedSyncIp = reservation.RoutingTarget;
                        ports = reservation.Ports;
                        resolvedPodIp = reservation.Ip;
                        endpointUrl = reservation.EndpointUrl;
                    }
                    else if (proxy is not Proxy)
                    {
                        reservedSyncIp = proxy.AcquireNextIPForSync();
                        ports = proxy.GetPorts(reservedSyncIp);
                        resolvedPodIp = proxy.ResolvePodIp(reservedSyncIp);
                        endpointUrl = proxy.ResolvePodEndpointUrl(reservedSyncIp);
                    }

                    if (!string.IsNullOrWhiteSpace(reservedSyncIp) &&
                        (!string.IsNullOrWhiteSpace(endpointUrl) ||
                         (!string.IsNullOrWhiteSpace(resolvedPodIp) &&
                          ports is { Count: > 0 })))
                    {
                        break;
                    }

                    proxy.ReleaseSyncIP(reservedSyncIp);
                    reservedSyncIp = null;
                    await Task.Delay(100, finalToken);
                }

                if (string.IsNullOrWhiteSpace(reservedSyncIp) ||
                    (string.IsNullOrWhiteSpace(endpointUrl) &&
                     (string.IsNullOrWhiteSpace(resolvedPodIp) ||
                      ports is null ||
                      ports.Count == 0)))
                {
                    throw new InvalidOperationException("Not port or IP available");
                }

                targetUrl = string.IsNullOrWhiteSpace(endpointUrl)
                    ? BuildPodTargetUrl(
                        functionUrl,
                        functionPath + functionQuery,
                        resolvedPodIp!,
                        ports!)
                    : CombinePaths(endpointUrl, functionPath + functionQuery);
            }
            else
            {
                targetUrl = await ComputeTargetUrlAsync(
                    functionUrl,
                    functionName,
                    functionPath,
                    functionQuery,
                    _namespaceSlimFaas,
                    proxy);
            }

            var lease = httpContext.Features.Get<DispatchLease>();
            activityTargetPod = reservedSyncIp ?? lease?.RoutingTarget;
            requestOutId = activityTracker.Record(NetworkActivityTracker.EventTypes.RequestOut, source, functionName,
                sourcePod: activitySourcePod, targetPod: activityTargetPod, correlationId: activityCorrelationId);

            logger.LogSendingSyncRequestTo(targetUrl);

            using var targetRequestMessage = CreateTargetMessage(httpContext, new Uri(targetUrl));

            slimFaasSyncConfiguration.Transport.Apply(targetRequestMessage, functionName);
            finalToken.ThrowIfCancellationRequested();
            if (lease?.Deadline is { } deadline)
            {
                deadline.Check();
                targetRequestMessage.Options.Set(QueueDispatchDeadline.Option, deadline);
            }
            // A lease can expire or be rejected before reaching transport. Count
            // actual sync dispatch attempts independently of sampled activity.
            long? dispatched = lease?.Dispatches?.Record();
            if (lease is not null) lease.TransportStarted = true;
            HttpResponseMessage responseMessage;
            try
            {
                responseMessage = await httpClient.SendAsync(targetRequestMessage,
                    HttpCompletionOption.ResponseHeadersRead, finalToken);
            }
            catch when (lease is not null &&
                targetRequestMessage.Options.TryGetValue(H2cNegotiationHandler.FailedBeforeSend, out bool unsent) && unsent)
            {
                if (dispatched is { } second) lease.Dispatches!.Undo(second);
                lease.TransportStarted = false;
                throw;
            }

            if (!string.IsNullOrWhiteSpace(reservedSyncIp) && proxy != null)
            {
                releaseReservedSyncIpOnError = false;
                return ReleaseSyncIPWhenResponseIsDisposed(responseMessage, proxy, reservedSyncIp);
            }

            return responseMessage;
        }
        catch (Exception e)
        {
            if (releaseReservedSyncIpOnError)
            {
                proxy?.ReleaseSyncIP(reservedSyncIp);
            }

            logger.LogErrorInSendHttpRequestSyncToTo(e, functionName, functionPath);
            throw;
        }
        finally
        {
            if (requestOutId is not null)
                activityTracker.Record(NetworkActivityTracker.EventTypes.RequestEnd, source, functionName,
                    sourcePod: activitySourcePod, targetPod: activityTargetPod, correlationId: requestOutId);
        }
    }


    private static void CopyFromOriginalRequestContentAndHeaders(CustomRequest context, HttpRequestMessage requestMessage, Stream? bodyOverrideStream = null)
    {
        string requestMethod = context.Method;

        if (!HttpMethods.IsGet(requestMethod) &&
            !HttpMethods.IsHead(requestMethod) &&
            !HttpMethods.IsDelete(requestMethod) &&
            !HttpMethods.IsTrace(requestMethod))
        {
            if (bodyOverrideStream != null)
                requestMessage.Content = new StreamContent(new NonDisposingReadStream(bodyOverrideStream));
            else if (context.Body != null)
                requestMessage.Content = new StreamContent(new MemoryStream(context.Body));
        }

        // Older queue entries may still contain connection-specific headers.
        HashSet<string>? connection = null;
        foreach (CustomHeader header in context.Headers.AsValueEnumerable()
                     .Where(static header => header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)))
            connection = ProxyHeaders.ConnectionTokens(header.Values, connection);

        foreach (CustomHeader header in context.Headers)
        {
            if (!ProxyHeaders.Forward(header.Key, connection)) continue;
            if (!requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Values))
                requestMessage.Content?.Headers.TryAddWithoutValidation(header.Key, header.Values);
        }
    }

    private static HttpRequestMessage CreateTargetMessage(CustomRequest context, Uri targetUri, Stream? bodyOverrideStream = null)
    {
        HttpRequestMessage requestMessage = new();
        CopyFromOriginalRequestContentAndHeaders(context, requestMessage, bodyOverrideStream);

        requestMessage.RequestUri = targetUri;
        requestMessage.Method = GetMethod(context.Method);

        return requestMessage;
    }

    private sealed class NonDisposingReadStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) =>
            inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            // The caller owns the underlying stream across retries.
            base.Dispose(disposing);
        }
    }

    private static HttpMethod GetMethod(string method)
    {
        if (HttpMethods.IsDelete(method))
        {
            return HttpMethod.Delete;
        }

        if (HttpMethods.IsGet(method))
        {
            return HttpMethod.Get;
        }

        if (HttpMethods.IsHead(method))
        {
            return HttpMethod.Head;
        }

        if (HttpMethods.IsOptions(method))
        {
            return HttpMethod.Options;
        }

        if (HttpMethods.IsPost(method))
        {
            return HttpMethod.Post;
        }

        if (HttpMethods.IsPut(method))
        {
            return HttpMethod.Put;
        }

        if (HttpMethods.IsTrace(method))
        {
            return HttpMethod.Trace;
        }

        return new HttpMethod(method);
    }

    public static async Task<string> ComputeTargetUrlAsync(string functionUrl, string customRequestFunctionName,
        string customRequestPath,
        string customRequestQuery, string namespaceSlimFaas, IProxy? proxy = null, string? reservedPodIp = null)
    {
        if (functionUrl.Contains("{pod_ip}", StringComparison.Ordinal) && proxy != null)
        {
           var target = reservedPodIp;
           var ports = proxy.GetPorts(target);
           var ip = proxy.ResolvePodIp(target);
           var endpointUrl = proxy.ResolvePodEndpointUrl(target);
           var count = 10;
           while ((string.IsNullOrWhiteSpace(target) ||
                   (string.IsNullOrWhiteSpace(endpointUrl) &&
                    (ports == null || ports.Count == 0 || string.IsNullOrEmpty(ip)))) &&
                  count > 0)
           {
               target = proxy.GetNextIP();
               ports = proxy.GetPorts(target);
               ip = proxy.ResolvePodIp(target);
               endpointUrl = proxy.ResolvePodEndpointUrl(target);
               count--;
               await Task.Delay(100);
           }

           if (string.IsNullOrWhiteSpace(target) ||
               (string.IsNullOrWhiteSpace(endpointUrl) &&
                (ports == null || string.IsNullOrEmpty(ip) || ports.Count == 0)))
           {
               throw new InvalidOperationException("Not port or IP available");
           }

           return string.IsNullOrWhiteSpace(endpointUrl)
               ? BuildPodTargetUrl(functionUrl, customRequestPath + customRequestQuery, ip!, ports!)
               : CombinePaths(endpointUrl, customRequestPath + customRequestQuery);
        }

        return CombinePaths(functionUrl.Replace("{function_name}", customRequestFunctionName, StringComparison.Ordinal).Replace("{namespace}", namespaceSlimFaas, StringComparison.Ordinal), customRequestPath +
               customRequestQuery);
    }

    public static string CombinePaths(string baseUrl, params string[] segments)
    {
        var builder = new StringBuilder(baseUrl.TrimEnd('/'));

        foreach (var segment in segments)
        {
            if (!string.IsNullOrEmpty(segment))
            {
                var cleanSegment = segment.Trim('/');
                if (!string.IsNullOrEmpty(cleanSegment))
                {
                    builder.Append('/');
                    builder.Append(cleanSegment);
                }
            }
        }

        return builder.ToString();
    }

    internal static string BuildPodTargetUrl(string functionUrl, string pathAndQuery, string ip, IList<int> ports)
    {
        string url = CombinePaths(functionUrl.Replace("{pod_ip}", ip, StringComparison.Ordinal), pathAndQuery);
        if (ports is { Count: > 0 })
        {
            url = url.Replace("{pod_port}", ports[0].ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            foreach (int port in ports)
            {
                var index = ports.IndexOf(port);
                url = url.Replace($"{{pod_port_{index}}}", port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            }
        }

        return url;
    }

    private static HttpResponseMessage ReleaseSyncIPWhenResponseIsDisposed(HttpResponseMessage responseMessage, IProxy proxy, string reservedSyncIp)
    {
        responseMessage.Content = new ReleaseOnDisposeHttpContent(
            responseMessage.Content,
            () => proxy.ReleaseSyncIP(reservedSyncIp));
        return responseMessage;
    }

    private sealed class ReleaseOnDisposeHttpContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Action _release;
        private int _released;

        public ReleaseOnDisposeHttpContent(HttpContent inner, Action release)
        {
            _inner = inner;
            _release = release;

            foreach (var header in _inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => _inner.CopyToAsync(stream);

        protected override Task<Stream> CreateContentReadStreamAsync()
            => _inner.ReadAsStreamAsync();

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => _inner.ReadAsStreamAsync(cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            if (_inner.Headers.ContentLength.HasValue)
            {
                length = _inner.Headers.ContentLength.Value;
                return true;
            }

            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    _release();
                }
            }

            base.Dispose(disposing);
        }
    }


    private static HttpRequestMessage CreateTargetMessage(HttpContext context, Uri targetUri)
    {
        HttpRequestMessage requestMessage = new();
        CopyFromOriginalRequestContentAndHeaders(context, requestMessage);

        requestMessage.RequestUri = targetUri;
        HashSet<string>? connection = ProxyHeaders.ConnectionTokens(context.Request.Headers.Connection);
        foreach (KeyValuePair<string, StringValues> header in context.Request.Headers)
        {
            if (!ProxyHeaders.Forward(header.Key, connection))
            {
                continue;
            }

            StringValues headerValue = header.Value;
            if (headerValue.Count == 1)
            {
                string? single = headerValue[0];
                if (single is null)
                {
                    continue;
                }

                if (!requestMessage.Headers.TryAddWithoutValidation(header.Key, single))
                {
                    requestMessage.Content?.Headers.TryAddWithoutValidation(header.Key, single);
                }
                continue;
            }

            string[] values = new string[headerValue.Count];
            int count = 0;
            for (int i = 0; i < headerValue.Count; i++)
            {
                if (headerValue[i] is { } value)
                {
                    values[count++] = value;
                }
            }
            if (count < values.Length)
            {
                Array.Resize(ref values, count);
            }
            if (!requestMessage.Headers.TryAddWithoutValidation(header.Key, values))
            {
                requestMessage.Content?.Headers.TryAddWithoutValidation(header.Key, values);
            }
        }

        requestMessage.Method = GetMethod(context.Request.Method);

        return requestMessage;
    }

    // A producer can pause until the function acknowledges a fragment. Flush before
    // waiting for more input, even for fragments smaller than an HTTP/2 DATA frame.
    private sealed class StreamingRequestContent(Stream source) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                while (true)
                {
                    int count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (count == 0) return;
                    await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static void CopyFromOriginalRequestContentAndHeaders(HttpContext context, HttpRequestMessage requestMessage)
    {
        string requestMethod = context.Request.Method;

        bool hasBody = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody
            ?? (context.Request.ContentLength > 0 || (!HttpMethods.IsGet(requestMethod) && !HttpMethods.IsHead(requestMethod) &&
                !HttpMethods.IsDelete(requestMethod) && !HttpMethods.IsTrace(requestMethod)));
        if (hasBody)
            requestMessage.Content = new StreamingRequestContent(context.Request.Body);
        else if (context.Request.ContentLength == 0 || context.Request.ContentType is not null)
            requestMessage.Content = new ByteArrayContent([]);
    }

}
