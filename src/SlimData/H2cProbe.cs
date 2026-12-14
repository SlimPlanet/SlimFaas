using System.Buffers.Binary;
using System.Net.Sockets;

namespace SlimData;

/// <summary>Check a cleartext HTTP port on a disposable connection before sending any request headers or body.</summary>
internal static class H2cProbe
{
    // RFC 9113 §3.4. The client preface is followed by an empty SETTINGS frame on stream zero.
    internal static ReadOnlySpan<byte> ClientPreface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;
    private static readonly byte[] Preface = [.. ClientPreface, 0, 0, 0, 4, 0, 0, 0, 0, 0];
    private static readonly byte[] Acknowledge = "\0\0\0\x04\x01\0\0\0\0"u8.ToArray();

    internal static async Task<bool?> DetectAsync(string host, int port, CancellationToken token)
    {
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(host, port, token).ConfigureAwait(false);
        using NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Preface, token).ConfigureAwait(false);
        byte[] header = new byte[9];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        if (header.AsSpan().StartsWith("HTTP/1."u8)) return false;

        // Only accept a complete, non-ACK server SETTINGS frame within the initial frame size limit.
        int length = BinaryPrimitives.ReadInt32BigEndian(header) >>> 8;
        if (header[3] != 4 || (header[4] & 1) != 0 ||
            (BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5)) & 0x7fffffff) != 0 ||
            length > 16384 || length % 6 != 0)
            return null;

        if (length > 0)
        {
            byte[] settings = new byte[length];
            await stream.ReadExactlyAsync(settings, token).ConfigureAwait(false);
            for (int i = 0; i < length; i += 6)
            {
                ushort id = BinaryPrimitives.ReadUInt16BigEndian(settings.AsSpan(i));
                uint value = BinaryPrimitives.ReadUInt32BigEndian(settings.AsSpan(i + 2));
                if ((id == 2 && value > 1) || (id == 4 && value > int.MaxValue) ||
                    (id == 5 && value is < 16384 or > 16777215))
                    return null;
            }
        }
        await stream.WriteAsync(Acknowledge, token).ConfigureAwait(false);
        return true;
    }
}
