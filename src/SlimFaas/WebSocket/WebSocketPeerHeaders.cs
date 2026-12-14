using ZLinq;

namespace SlimFaas.WebSocket;

internal static class WebSocketPeerHeaders
{
    internal static Dictionary<string, string[]> Filter(Dictionary<string, string[]> headers)
    {
        HashSet<string>? connection = null;
        foreach (var (name, values) in headers)
            if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                connection = ProxyHeaders.ConnectionTokens(values, connection);
        return headers.AsValueEnumerable().Where(header => ProxyHeaders.Forward(header.Key, connection) &&
            !header.Key.Equals(WebSocketPeerAuthorization.ContextHeader, StringComparison.OrdinalIgnoreCase) &&
            !header.Key.Equals(WebSocketPeerAuthorization.SignatureHeader, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(static header => header.Key, static header => header.Value, StringComparer.OrdinalIgnoreCase);
    }
}
