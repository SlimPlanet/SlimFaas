using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FibonacciSample;

// Opt-in, independent receiver evidence for the mixed HTTP benchmark.
internal sealed class ComputeJournal(string path, string function)
{
    private readonly Lock _gate = new();

    internal static ComputeJournal? Open(string? directory, string function)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        Directory.CreateDirectory(directory);
        return new ComputeJournal(Path.Combine(directory, $"compute-{Guid.NewGuid():N}.jsonl"), function);
    }

    internal void Record(HttpContext context, JsonElement body, string kind)
    {
        var headers = context.Request.Headers;
        if (!headers.TryGetValue("X-Chaos-Id", out var id)) return;
        byte[] payload = Encoding.UTF8.GetBytes(body.GetRawText());
        lock (_gate)
        {
            using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using (var json = new Utf8JsonWriter(file))
            {
                json.WriteStartObject();
                json.WriteString("id", id.ToString());
                json.WriteString("element_id", headers["SlimFaas-Element-Id"].ToString());
                json.WriteString("function", function);
                json.WriteString("event", kind);
                json.WriteNumber("utc", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d);
                json.WriteNumber("bytes", payload.Length);
                json.WriteString("sha256", Convert.ToHexStringLower(SHA256.HashData(payload)));
                json.WriteEndObject();
            }
            file.WriteByte((byte)'\n');
            file.Flush(flushToDisk: true);
        }
    }
}
