using System.Net;

namespace SlimData;

internal sealed class DispatchInvalidatedException : InvalidOperationException
{
    public DispatchInvalidatedException() : base("HTTP target changed before dispatch.") { }
    public DispatchInvalidatedException(string message) : base(message) { }
    public DispatchInvalidatedException(string message, Exception innerException) : base(message, innerException) { }
}

internal readonly record struct QueueDispatchDeadline(TimeProvider Clock, long Ticks, long? Started = null)
{
    internal CancellationToken StopBeforeSend { get; init; }
    internal Func<bool>? IsCurrent { get; init; }
    internal static readonly HttpRequestOptionsKey<QueueDispatchDeadline> Option = new("SlimFaas.QueueDeadline");

    // Queue attempts use a committed UTC deadline. Sync waits use the original
    // monotonic start and duration, including time spent waiting for capacity.
    internal TimeSpan Remaining => Started is { } start
        ? TimeSpan.FromTicks(Ticks) - Clock.GetElapsedTime(start)
        : TimeSpan.FromTicks(Ticks - Clock.GetUtcNow().Ticks);

    internal bool Invalidated => StopBeforeSend.IsCancellationRequested || IsCurrent?.Invoke() == false;

    internal void Check()
    {
        if (Invalidated) throw new DispatchInvalidatedException();
        if (Remaining <= TimeSpan.Zero) throw new TimeoutException("HTTP wait expired before dispatch.");
    }
}

/// <summary>Negotiate before sending the request. HTTPS uses the socket handler's ALPN policy.</summary>
internal sealed class H2cNegotiationHandler(H2cProtocolCache cache, bool useFunctionName = false) : DelegatingHandler
{
    internal static readonly HttpRequestOptionsKey<string> FunctionName = new("SlimFaas.FunctionName");

    internal static readonly HttpRequestOptionsKey<bool> FailedBeforeSend = new("SlimFaas.FailedBeforeSend");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri uri = request.RequestUri!;
        if (uri.Scheme != Uri.UriSchemeHttp)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        string key;
        if (useFunctionName)
        {
            if (!request.Options.TryGetValue(FunctionName, out string? name) || string.IsNullOrEmpty(name))
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            key = name;
        }
        else
        {
            // Different SlimData members may run different versions during a rolling update.
            key = uri.Authority;
        }

        Task<H2cProtocolCache.Observation> probe;
        H2cProtocolCache.Observation observation;
        try
        {
            probe = cache.Resolve(key, uri);
            if (request.Options.TryGetValue(QueueDispatchDeadline.Option, out var deadline))
            {
                var remaining = deadline.Remaining;
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("HTTP wait expired before discovery.");
                // Stop cancels only this wait. The shared discovery and an
                // already dispatched exchange have independent lifetimes.
                using var wait = !probe.IsCompleted && deadline.StopBeforeSend.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.StopBeforeSend) : null;
                try
                {
                    observation = await probe.WaitAsync(remaining, deadline.Clock, wait?.Token ?? cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (deadline.Invalidated)
                {
                    throw new DispatchInvalidatedException();
                }
                deadline.Check();
            }
            else observation = await probe.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            // No application bytes can have reached the inner handler yet.
            request.Options.Set(FailedBeforeSend, true);
            throw;
        }
        request.Version = observation.Http2 == true ? HttpVersion.Version20 : HttpVersion.Version11;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        try
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (observation.Http2 is null && response.IsSuccessStatusCode)
                cache.ConfirmHttp11(key, probe);
            return response;
        }
        catch (HttpRequestException)
        {
            // Only a subsequent call may redetect. The current request may already have executed.
            cache.Forget(key, probe);
            throw;
        }
    }
}

internal static class SlimDataHttpTransport
{
    internal static IHttpClientBuilder PreferSlimDataHttp2(this IHttpClientBuilder builder) =>
        builder.ConfigureHttpClient(static client =>
        {
            client.DefaultRequestVersion = HttpVersion.Version20;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }).AddHttpMessageHandler(static services => new H2cNegotiationHandler(services.GetRequiredService<H2cProtocolCache>()));
}
