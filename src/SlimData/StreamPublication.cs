using System.Security.Cryptography;
using System.Text;
using MemoryPack;
using SlimData.Commands;

namespace SlimData;

[MemoryPackable]
public sealed partial class StreamPublication
{
    public string? Key { get; set; }
    public string? Digest { get; set; }
    public string? ProducerFunction { get; set; }
    public string? ExecutionId { get; set; }
    public int TryNumber { get; set; }
    public string? ProofHash { get; set; }

    internal static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // A dequeue transaction can contain several executions. Never expose the shared transaction identifier.
    internal static string Token(string function, string execution, int number, string transaction)
    {
        string prefix = FormattableString.Invariant($"{function}:{execution}:{number}");
        return prefix + ":" + HashText(prefix + ":" + transaction);
    }

    internal string ReceiptKey() => HashText($"{ProofHash}:{Key}");
}

public static partial class DurableStreamStore
{
    private static string PublicationsKey(string stream) => "\0stream:publications:" + stream;
    private static string ReceiptsKey(string stream) => "\0stream:receipts:" + stream;

    public static StreamPublication? Publication(SlimDataPayload payload, string stream, string id) =>
        Decode<StreamPublication>(Hash(payload, PublicationsKey(stream)).GetValueOrDefault(id));

    private static DurableStreamMutationResult? CheckPublication(SlimDataPayload payload, string stream,
        StreamPublication publication, long now)
    {
        if (publication.Key is not null &&
            Hash(payload, ReceiptsKey(stream)).TryGetValue(publication.ReceiptKey(), out var receipt))
        {
            string id = Encoding.UTF8.GetString(receipt.Span);
            return Publication(payload, stream, id)?.Digest == publication.Digest
                ? new() { Status = 201, MessageId = id, Unchanged = true }
                : Error(409, "Conflicting publication for this idempotency key.");
        }
        if (publication.ProducerFunction is not { } function) return null;
        if (payload.Queues.TryGetValue("Queue:" + function, out var queue))
        {
            foreach (var item in queue)
            {
                if (item.Id != publication.ExecutionId || !item.IsRunning(now) || item.GetTryNumber() != publication.TryNumber)
                    continue;
                string token = StreamPublication.Token(function, item.Id, publication.TryNumber, item.RetryQueueElements[^1].IdTransaction);
                if (StreamPublication.HashText(token) == publication.ProofHash) return null;
            }
        }
        return Error(409, "Producer attempt is no longer active.");
    }

    private static void SavePublication(SlimDataState state, string stream, string id, StreamPublication publication)
    {
        Put(state, PublicationsKey(stream), id, MemoryPackPayload.Serialize(publication));
        if (publication.Key is not null) Put(state, ReceiptsKey(stream), publication.ReceiptKey(), Encoding.UTF8.GetBytes(id));
    }

    private static void ForgetPublication(SlimDataState state, string stream, string id)
    {
        var publication = Publication(state.CapturePayload(), stream, id);
        if (publication is null) return;
        if (publication.Key is not null) Remove(state, ReceiptsKey(stream), publication.ReceiptKey());
        Remove(state, PublicationsKey(stream), id);
    }
}
