using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using SlimData;

namespace SlimFaas;

/// <summary>One long-lived function pool per transport configuration. SocketsHttpHandler partitions by origin.</summary>
internal sealed class FunctionHttpHandler(bool allowUnsecureSsl, FunctionProtocolDiscovery? discovery = null) : HttpMessageHandler
{
    internal static readonly HttpRequestOptionsKey<FunctionHttpTransport> Transport = new("SlimFaas.HttpTransport");
    private readonly FunctionProtocolDiscovery _discovery = discovery ?? new();
    private readonly ConcurrentDictionary<FunctionHttpTransport, Lazy<HttpMessageInvoker>> _pools = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        FunctionHttpTransport settings = request.Options.TryGetValue(Transport, out FunctionHttpTransport? value)
            ? value : FunctionHttpTransport.Default;
        Lazy<HttpMessageInvoker> pool = _pools.GetOrAdd(settings, static (key, owner) =>
            new Lazy<HttpMessageInvoker>(() => owner.CreatePool(key)), this);
        HttpResponseMessage response = await pool.Value.SendAsync(request, cancellationToken).ConfigureAwait(false);
        ApplicationHttpMetrics.Response(response.Version);
        return response;
    }

    private HttpMessageInvoker CreatePool(FunctionHttpTransport settings)
    {
#pragma warning disable CA2000 // The returned HttpMessageInvoker owns its handler.
        SocketsHttpHandler handler = InternalHttpClientHandler.CreateForFunctions(allowUnsecureSsl);
#pragma warning restore CA2000
        handler.EnableMultipleHttp2Connections = settings.EnableMultipleHttp2Connections;
        handler.MaxConnectionsPerServer = settings.MaxConnectionsPerServer;
        handler.PlaintextStreamFilter = ApplicationHttpMetrics.TrackConnection;
        // MaxConnectionsPerServer only limits HTTP/1.x sockets in SocketsHttpHandler.
        if (settings.EnableMultipleHttp2Connections && settings.MaxConnectionsPerServer < int.MaxValue)
            handler.ConnectCallback = new ConnectionLimit(settings.MaxConnectionsPerServer).ConnectAsync;
#pragma warning disable CA2000 // The invoker owns both handlers and the pool disposes the invoker.
        if (settings.Protocol == FunctionHttpProtocol.Auto)
            return new HttpMessageInvoker(new H2cNegotiationHandler(_discovery.Cache, useFunctionName: true) { InnerHandler = handler });
#pragma warning restore CA2000
        return new HttpMessageInvoker(handler);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            foreach (Lazy<HttpMessageInvoker> pool in _pools.Values)
                if (pool.IsValueCreated) pool.Value.Dispose();
        base.Dispose(disposing);
    }

    private sealed class ConnectionLimit(int maximum)
    {
        private readonly Dictionary<DnsEndPoint, Gate> _destinations = [];

        internal async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
        {
            DnsEndPoint endpoint = context.DnsEndPoint;
            Gate gate;
            lock (_destinations)
            {
                if (!_destinations.TryGetValue(endpoint, out gate!))
                {
                    gate = new Gate(maximum);
                    _destinations.Add(endpoint, gate);
                }
                gate.Users++;
            }

            bool acquired = false;
            Socket? socket = null;
            try
            {
                await gate.Slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
#pragma warning disable CA2000 // LimitedStream owns the socket on success. The catch disposes it on failure.
                socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
#pragma warning restore CA2000
                await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                return new LimitedStream(socket, () => Release(endpoint, gate, true));
            }
            catch
            {
                socket?.Dispose();
                Release(endpoint, gate, acquired);
                throw;
            }
        }

        private void Release(DnsEndPoint endpoint, Gate gate, bool acquired)
        {
            lock (_destinations)
            {
                if (acquired) gate.Slots.Release();
                if (--gate.Users == 0)
                {
                    _destinations.Remove(endpoint);
                    gate.Dispose();
                }
            }
        }

        private sealed class Gate(int limit) : IDisposable
        {
            internal SemaphoreSlim Slots { get; } = new(limit);
            internal int Users { get; set; }
            public void Dispose() => Slots.Dispose();
        }

        private sealed class LimitedStream(Socket socket, Action release) : NetworkStream(socket, ownsSocket: true)
        {
            private Action? _release = release;

            protected override void Dispose(bool disposing)
            {
                try { base.Dispose(disposing); }
                finally { Interlocked.Exchange(ref _release, null)?.Invoke(); }
            }
        }
    }
}
