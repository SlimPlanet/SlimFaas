using System.Net;

namespace SlimData;

/// <summary>Negotiate before sending the request. HTTPS uses the socket handler's ALPN policy.</summary>
internal sealed class H2cNegotiationHandler(H2cProtocolCache cache, bool useFunctionName = false) : DelegatingHandler
{
    internal static readonly HttpRequestOptionsKey<string> FunctionName = new("SlimFaas.FunctionName");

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

        Task<H2cProtocolCache.Observation> probe = cache.Resolve(key, uri);
        H2cProtocolCache.Observation observation = await probe.WaitAsync(cancellationToken).ConfigureAwait(false);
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
