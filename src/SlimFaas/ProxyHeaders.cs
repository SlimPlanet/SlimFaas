using System.Collections.Frozen;

namespace SlimFaas;

internal static class ProxyHeaders
{
    private static readonly FrozenSet<string> Excluded = new[]
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "HTTP2-Settings", "Host"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool Forward(string name, HashSet<string>? connection)
        => !Excluded.Contains(name) && connection?.Contains(name) != true;

    internal static HashSet<string>? ConnectionTokens(IEnumerable<string?>? values, HashSet<string>? tokens = null)
    {
        if (values is null) return tokens;
        foreach (string? value in values)
        {
            if (value is null) continue;
            foreach (string token in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                (tokens ??= new(StringComparer.OrdinalIgnoreCase)).Add(token);
        }
        return tokens;
    }

    internal static List<CustomHeader> Capture(IHeaderDictionary headers)
    {
        var connection = ConnectionTokens(headers.Connection);
        var result = new List<CustomHeader>(headers.Count);
        foreach (var header in headers)
            if (Forward(header.Key, connection))
                result.Add(new CustomHeader(header.Key, header.Value.ToArray()));
        return result;
    }
}
