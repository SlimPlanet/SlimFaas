using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SlimFaas.Options;

namespace SlimFaas;

internal static class ApplicationHttpListeners
{
    internal static void Validate(SlimFaasOptions options, IList<int> declaredPorts, int raftPort)
    {
        var seen = new HashSet<int>();
        foreach (int port in options.H2cPorts.Concat(options.HttpsPorts))
        {
            if (port is < 1 or > 65535 || port == raftPort || port == options.WebSocketPort ||
                !declaredPorts.Contains(port) || !seen.Add(port))
                throw new InvalidOperationException("SlimFaas:H2cPorts and HttpsPorts must select distinct, declared application ports separate from Raft and WebSocket.");
        }
    }

    internal static void Configure(ListenOptions listener, bool h2c, bool https)
    {
        if (https)
        {
            listener.Protocols = HttpProtocols.Http1AndHttp2;
            listener.UseHttps();
        }
        else
        {
            listener.Protocols = h2c ? HttpProtocols.Http2 : HttpProtocols.Http1;
        }
        listener.Use(next => connection => ApplicationHttpMetrics.TrackIncomingAsync(connection, next, h2c));
    }
}
