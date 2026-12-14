using System.Net;
using System.Text.Json.Serialization;
using SlimData;

namespace SlimFaas;

[JsonConverter(typeof(JsonStringEnumConverter<FunctionHttpProtocol>))]
public enum FunctionHttpProtocol
{
    Http11,
    Http2OrLower,
    Http2,
    H2c,
    Auto
}

public sealed record FunctionHttpTransport
{
    internal static readonly FunctionHttpTransport Default = new();
    public FunctionHttpProtocol Protocol { get; init; } = FunctionHttpProtocol.Auto;
    public bool UseTls { get; init; }
    public bool EnableMultipleHttp2Connections { get; init; } = true;
    public int MaxConnectionsPerServer { get; init; } = int.MaxValue;

    internal void Apply(HttpRequestMessage request, string functionName)
    {
        Uri destination = request.RequestUri!;
        if (UseTls && destination.Scheme == Uri.UriSchemeHttp)
            request.RequestUri = new UriBuilder(destination) { Scheme = Uri.UriSchemeHttps }.Uri;

        bool tls = request.RequestUri!.Scheme == Uri.UriSchemeHttps;
        if ((Protocol == FunctionHttpProtocol.Http2 && !tls) ||
            (Protocol == FunctionHttpProtocol.H2c && tls))
            throw new HttpRequestException("Http2 requires an HTTPS destination and H2c requires an HTTP destination.");

        // Cleartext Auto starts with a safe HTTP/1.1 policy. The function handler upgrades it
        // to exact HTTP/2 only after discovering the destination's capabilities.
        request.Version = Protocol == FunctionHttpProtocol.Http11 || (Protocol == FunctionHttpProtocol.Auto && !tls)
            ? HttpVersion.Version11 : HttpVersion.Version20;
        request.VersionPolicy = Protocol is FunctionHttpProtocol.Auto or FunctionHttpProtocol.Http11 or FunctionHttpProtocol.Http2OrLower
            ? HttpVersionPolicy.RequestVersionOrLower
            : HttpVersionPolicy.RequestVersionExact;
        request.Options.Set(FunctionHttpHandler.Transport, this);
        if (Protocol == FunctionHttpProtocol.Auto && !tls)
            request.Options.Set(H2cNegotiationHandler.FunctionName, functionName);
    }
}
