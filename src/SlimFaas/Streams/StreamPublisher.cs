using System.Globalization;
using System.Security.Cryptography;
using MemoryPack;
using SlimData;

namespace SlimFaas.Streams;

internal static class StreamPublisher
{
    internal const string Token = "SlimFaas-Producer-Token";
    internal const string Idempotency = "SlimFaas-Idempotency-Key";

    internal static void AttachToken(CustomRequest request, QueueData item)
    {
        request.Headers.RemoveAll(header => header.Key.Equals(Token, StringComparison.OrdinalIgnoreCase));
        if (item.ProducerToken is not null) request.Headers.Add(new(Token, [item.ProducerToken]));
    }

    internal static bool TryParse(IHeaderDictionary headers, out StreamPublication? publication)
    {
        publication = null;
        if (!headers.ContainsKey(Token) && !headers.ContainsKey(Idempotency)) return true;
        publication = new();
        if (headers.TryGetValue(Idempotency, out var key))
        {
            if (key.Count != 1 || string.IsNullOrWhiteSpace(key[0]) || key[0]!.Length > 256) return false;
            publication.Key = key[0];
        }
        if (!headers.TryGetValue(Token, out var raw)) return true;
        if (raw.Count != 1 || raw[0] is not { Length: <= 640 } token) return false;
        string[] fields = token.Split(':');
        if (fields.Length != 4 || !DurableStreamStore.IsSafeName(fields[0]) || !DurableStreamStore.IsSafeName(fields[1]) ||
            !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int number) || fields[3].Length != 64)
            return false;
        publication.ProducerFunction = fields[0];
        publication.ExecutionId = fields[1];
        publication.TryNumber = number;
        publication.ProofHash = StreamPublication.HashText(token);
        return true;
    }

    internal static void Prepare(CustomRequest request, StreamPublication publication)
    {
        request.Headers.RemoveAll(header => header.Key.StartsWith("SlimFaas-", StringComparison.OrdinalIgnoreCase));
        if (publication.Key is null) return;
        // Transport framing and trace context may change on a retransmission.
        var canonical = request.Headers.Where(header => header.Key.ToUpperInvariant() is not
                ("CONTENT-LENGTH" or "TRACEPARENT" or "TRACESTATE" or "DATE" or "USER-AGENT" or "X-REQUEST-ID"))
            .Select(header => header with { Key = header.Key.ToUpperInvariant() })
            .OrderBy(header => header.Key, StringComparer.Ordinal).ToList();
        publication.Digest = Convert.ToHexString(SHA256.HashData(
            MemoryPackSerializer.Serialize(request with { Headers = canonical })));
    }

    internal static void Forward(CustomRequest request, StreamPublication? publication)
    {
        if (publication?.ExecutionId is not { } id) return;
        string number = publication.TryNumber.ToString(CultureInfo.InvariantCulture);
        request.Headers.Add(new("SlimFaas-Producer-Execution-Id", [id]));
        request.Headers.Add(new("SlimFaas-Producer-Attempt-Id", [id + "." + number]));
        request.Headers.Add(new("SlimFaas-Producer-Try-Number", [number]));
    }
}
