using System.Text;
using SlimData;
using SlimFaas.Local;

namespace SlimFaas.Tests.Local;

public sealed class LocalTcpGatewayTests
{
    [Theory]
    [InlineData("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\npayload", 24, true)]
    [InlineData("PRI * HTTP/2.0\r\n\r\n", 18, false)]
    [InlineData("POST /function HTTP/1.1\r\n", 2, false)]
    [InlineData("GET / HTTP/1.1\r\n", 1, false)]
    [InlineData("", 0, false)]
    public async Task Fragmented_preface_preserves_bytes_and_stops_on_first_mismatch(string input, int length, bool h2c)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(input);
        using var stream = new FragmentedStream(bytes);
        ReadOnlyMemory<byte> prefix = await LocalTcpGateway.ReadPrefixAsync(stream, CancellationToken.None);
        Assert.Equal(length, prefix.Length);
        Assert.Equal(h2c, prefix.Span.SequenceEqual(H2cProbe.ClientPreface));
        Assert.Equal(bytes[..length], prefix.ToArray());
        Assert.Equal(length, stream.Position);
    }

    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..1], cancellationToken);
    }
}
