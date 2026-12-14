using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Prometheus;
using SlimData;

namespace SlimFaas;

internal static class ApplicationHttpMetrics
{
    private static readonly Counter Requests = Metrics.CreateCounter("slimfaas_application_http_requests_total",
        "Application requests received and upstream responses received, by actual HTTP version.", "direction", "protocol");
    private static readonly Gauge Connections = Metrics.CreateGauge("slimfaas_application_http_connections",
        "Currently open application connections, including idle pooled connections.", "direction", "protocol");

    private static readonly Counter DataRequests = Metrics.CreateCounter("slimfaas_slimdata_http_requests_total",
        "Requests on the private SlimData listener by operation and negotiated HTTP version.", "operation", "protocol");

    internal static void SlimDataRequest(HttpRequest request)
    {
        string? operation = SlimDataOperation(request);
        if (operation is not null)
            DataRequests.WithLabels(operation, request.Protocol).Inc();
    }

    private static string? SlimDataOperation(HttpRequest request)
    {
        if (request.Headers.ContainsKey(RaftAppendEntriesCommitIndexGuard.MessageTypeHeader)) return "raft";
        PathString path = request.Path;
        if (path.Equals(Startup.CommandBatchResource, StringComparison.OrdinalIgnoreCase)) return "batch";
        if (path.Equals(Startup.ProtocolResource, StringComparison.OrdinalIgnoreCase)) return "protocol";
        if (path.Equals(Startup.MembershipAnnounceResource, StringComparison.OrdinalIgnoreCase)) return "membership";
        return path.StartsWithSegments("/cluster/files", StringComparison.OrdinalIgnoreCase) ? "files" : null;
    }

    internal static void Request(string protocol) => Requests.WithLabels("incoming", protocol).Inc();
    internal static void Response(Version version) => Requests.WithLabels("outgoing", Protocol(version)).Inc();
    private static string Protocol(Version version) => version switch
    {
        { Major: 2 } => "HTTP/2",
        { Minor: 0 } => "HTTP/1.0",
        _ => "HTTP/1.1"
    };

    internal static async Task TrackIncomingAsync(ConnectionContext connection, ConnectionDelegate next, bool h2c)
    {
        ITlsApplicationProtocolFeature? tls = connection.Features.Get<ITlsApplicationProtocolFeature>();
        bool http2 = h2c || (tls is not null && tls.ApplicationProtocol.Span.SequenceEqual("h2"u8));
        using IDisposable lifetime = Connections.WithLabels("incoming", http2 ? "HTTP/2" : "HTTP/1.1").TrackInProgress();
        await next(connection).ConfigureAwait(false);
    }

    internal static ValueTask<Stream> TrackConnection(SocketsHttpPlaintextStreamFilterContext context, CancellationToken _)
    {
        Gauge.Child gauge = Connections.WithLabels("outgoing", Protocol(context.NegotiatedHttpVersion));
#pragma warning disable CA2000 // SocketsHttpHandler owns the stream returned by its filter.
        return ValueTask.FromResult<Stream>(new ConnectionStream(context.PlaintextStream, gauge.TrackInProgress()));
#pragma warning restore CA2000
    }

    private sealed class ConnectionStream(Stream inner, IDisposable lifetime) : Stream
    {
        private int _disposed;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.WriteAsync(buffer, offset, count, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                lifetime.Dispose();
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
