using System.Collections.Frozen;
using ZLinq;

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
            {
                tokens ??= [with(StringComparer.OrdinalIgnoreCase)];
                tokens.Add(token);
            }
        }
        return tokens;
    }

    internal static List<CustomHeader> Capture(IHeaderDictionary headers)
    {
        HashSet<string>? connection = ConnectionTokens(headers.Connection);
        return headers.AsValueEnumerable()
            .Where(header => Forward(header.Key, connection))
            .Select(static header => new CustomHeader(header.Key, header.Value.ToArray()))
            .ToList();
    }
}
