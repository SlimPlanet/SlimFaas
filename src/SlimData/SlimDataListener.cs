using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace SlimData;

/// <summary>Serve HTTP/1.1 and prior-knowledge h2c on the existing private SlimData socket.</summary>
internal static class SlimDataListener
{
    internal static void Listen(KestrelServerOptions server, int port, IPAddress? address = null)
    {
        // Kestrel selects HTTP/1.1 on a mixed listener without TLS. Build two Kestrel
        // pipelines, but bind only one socket. The original connection (including its
        // unread preface, endpoints and lifetime) goes directly to the chosen pipeline.
#pragma warning disable CA2000 // Kestrel owns the IConnectionListener returned by Factory.BindAsync.
        var http2 = new Http2EndPoint();
#pragma warning restore CA2000
        server.Listen(http2, options =>
        {
            options.Protocols = HttpProtocols.Http2;
            options.Use(next =>
            {
                http2.Process = next;
                return next;
            });
        });
        if (address is null)
            server.ListenAnyIP(port, Configure);
        else
            server.Listen(address, port, Configure);

        void Configure(ListenOptions options)
        {
            options.Protocols = HttpProtocols.Http1;
            options.Use(next => connection => DispatchAsync(connection, next, http2.Process));
        }
    }

    private static async Task DispatchAsync(ConnectionContext connection, ConnectionDelegate http1, ConnectionDelegate http2)
    {
        bool h2;
        using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                h2 = await HasHttp2PrefaceAsync(connection.Transport.Input, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                return;
            }
        }
        await (h2 ? http2 : http1)(connection).ConfigureAwait(false);
    }

    internal static async ValueTask<bool> HasHttp2PrefaceAsync(PipeReader input, CancellationToken token)
    {
        int length = H2cProbe.ClientPreface.Length;
        int examined = 0;
        while (true)
        {
            ReadResult result = await input.ReadAsync(token).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;
            int count = (int)Math.Min(buffer.Length, length);
            bool matches = new SequenceReader<byte>(buffer).IsNext(H2cProbe.ClientPreface[..count]);
            if (!matches || count == length || result.IsCompleted || result.IsCanceled)
            {
                // Leave all bytes for Kestrel. PipeReader requires a monotonic examined position.
                input.AdvanceTo(buffer.Start, buffer.GetPosition(examined));
                return matches && count == length;
            }
            examined = count;
            input.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    // Kestrel builds its HTTP/2 pipeline for this logical endpoint before binding the TCP listener.
    private sealed class Http2EndPoint : EndPoint, IConnectionListener
    {
        internal ConnectionDelegate Process { get; set; } = null!;
        public override string ToString() => "slimdata-h2c";
        public EndPoint EndPoint => this;
        public ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask UnbindAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask DisposeAsync() => default;
    }

    internal sealed class Factory : IConnectionListenerFactory, IConnectionListenerFactorySelector
    {
        public bool CanBind(EndPoint endpoint) => endpoint is Http2EndPoint;
        public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult((IConnectionListener)endpoint);
    }
}
