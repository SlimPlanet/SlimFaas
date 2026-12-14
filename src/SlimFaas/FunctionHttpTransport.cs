using System.Net;
using System.Text.Json.Serialization;

namespace SlimFaas;

[JsonConverter(typeof(JsonStringEnumConverter<FunctionHttpProtocol>))]
public enum FunctionHttpProtocol
{
    Http11,
    Http2OrLower,
    Http2,
    H2c
}

public sealed record FunctionHttpTransport
{
    internal static readonly FunctionHttpTransport Default = new();
    public FunctionHttpProtocol Protocol { get; init; }
    public bool UseTls { get; init; }
    public bool EnableMultipleHttp2Connections { get; init; }
    public int MaxConnectionsPerServer { get; init; } = int.MaxValue;

    internal void Apply(HttpRequestMessage request)
    {
        var destination = request.RequestUri!;
        if (UseTls && destination.Scheme == Uri.UriSchemeHttp)
            request.RequestUri = new UriBuilder(destination) { Scheme = Uri.UriSchemeHttps }.Uri;

        bool tls = request.RequestUri!.Scheme == Uri.UriSchemeHttps;
        if ((Protocol == FunctionHttpProtocol.Http2 && !tls) ||
            (Protocol == FunctionHttpProtocol.H2c && tls))
            throw new HttpRequestException("Http2 requires an HTTPS destination and H2c requires an HTTP destination.");

        request.Version = Protocol == FunctionHttpProtocol.Http11 ? HttpVersion.Version11 : HttpVersion.Version20;
        request.VersionPolicy = Protocol is FunctionHttpProtocol.Http11 or FunctionHttpProtocol.Http2OrLower
            ? HttpVersionPolicy.RequestVersionOrLower
            : HttpVersionPolicy.RequestVersionExact;
        request.Options.Set(FunctionHttpHandler.Transport, this);
    }
}
