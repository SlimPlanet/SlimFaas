using System.Net;
using System.Net.Sockets;
using SlimData;

namespace SlimFaas.Local;

public sealed class LocalTcpGateway : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly LocalNodeManager _nodes;
    private readonly CancellationTokenSource _stopping = new();
    private Task? _acceptTask;
    private int _next;

    public LocalTcpGateway(int port, LocalNodeManager nodes)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _nodes = nodes;
    }

    public void Start()
    {
        _listener.Start();
        _acceptTask = AcceptLoopAsync(_stopping.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken);
                _ = HandleAsync(client, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (SocketException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            IReadOnlyList<int> ready = _nodes.ReadyHttpPorts;
            if (ready.Count == 0)
            {
                const string body = "SlimFaas is not ready.\n";
                byte[] unavailable = System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 503 Service Unavailable\r\nConnection: close\r\n" +
                    $"Content-Length: {System.Text.Encoding.ASCII.GetByteCount(body)}\r\n\r\n{body}");
                await client.GetStream().WriteAsync(unavailable, cancellationToken);
                return;
            }

            int index = (int)((uint)(Interlocked.Increment(ref _next) - 1) % (uint)ready.Count);
            using var upstream = new TcpClient();
            try
            {
                NetworkStream clientStream = client.GetStream();
                int port = ready[index];
                ReadOnlyMemory<byte> prefix = default;
                if (_nodes.H2cPortFor(port) is int h2c)
                {
                    prefix = await ReadPrefixAsync(clientStream, cancellationToken);
                    if (prefix.IsEmpty) return;
                    if (prefix.Span.SequenceEqual(H2cProbe.ClientPreface)) port = h2c;
                }
                await upstream.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
                NetworkStream upstreamStream = upstream.GetStream();
                if (!prefix.IsEmpty) await upstreamStream.WriteAsync(prefix, cancellationToken);
                Task toUpstream = clientStream.CopyToAsync(upstreamStream, cancellationToken);
                Task toClient = upstreamStream.CopyToAsync(clientStream, cancellationToken);
                await Task.WhenAny(toUpstream, toClient);
            }
            catch (Exception exception) when (
                exception is SocketException or IOException or OperationCanceledException)
            {
                // This is deliberately not retried. A new connection will select
                // another ready node.
            }
        }
    }

    // Cleartext Kestrel listeners accept one protocol each. Preserve every byte, including
    // partial prefaces, and stop reading as soon as an HTTP/1.x method diverges.
    internal static async Task<ReadOnlyMemory<byte>> ReadPrefixAsync(Stream stream, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        byte[] buffer = new byte[H2cProbe.ClientPreface.Length];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token);
            if (read == 0) break;
            length += read;
            if (!H2cProbe.ClientPreface.StartsWith(buffer.AsSpan(0, length))) break;
        }
        return buffer.AsMemory(0, length);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Dispose();
        if (_acceptTask is not null)
            await _acceptTask;
        _stopping.Dispose();
    }
}
