using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;

namespace SlimFaasBenchmark;

/// <summary>The controller owns the reservation barrier, restart and independent receipt audit.</summary>
internal static class QueueDepthRunner
{
    internal static async Task<int> FillAsync(CommandArguments arguments)
    {
        var nodes = arguments.GetUriList("node-urls", "http://127.0.0.1:30121");
        if (nodes.Count != 3 || nodes.Distinct().Count() != 3)
            throw new ArgumentException("Queue depth needs three distinct gateways.");
        int count = arguments.GetInt("messages", 10000, 3, 1_000_000);
        int concurrency = arguments.GetInt("concurrency", 32, 1, 128);
        int size = arguments.GetInt("payload-bytes", 128, 128, 2 * 1024 * 1024);
        bool chunked = arguments.GetInt("chunked", 0, 0, 1) == 1;
        bool mixed = arguments.GetInt("mixed", 0, 0, 1) == 1;
        if ((mixed && (size != 4096 || count % 20 != 0)) ||
            (long)count * (mixed ? 108749 : size) > 4_096_000_000L)
            throw new ArgumentException("Invalid 95/5 mix or payload budget exceeded.");
        string output = arguments.GetOptional("output") ?? throw new ArgumentException("--output is required.");
        using var log = new FileStream(Path.Combine(output, "accepted.csv"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var journal = new StreamWriter(log);
        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };
        using var generator = new StreamWriter(Path.Combine(output, "generator.csv"));
        using var process = Process.GetCurrentProcess();
        await generator.WriteLineAsync("epoch_ms,accepted,cpu_ticks,gc_pause_ticks,threads,pending");
        int entries = 0;
        void Observe()
        {
            generator.WriteLine(FormattableString.Invariant($"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},{entries},{process.TotalProcessorTime.Ticks},{GC.GetTotalPauseDuration().Ticks},{ThreadPool.ThreadCount},{ThreadPool.PendingWorkItemCount}"));
        }
        Observe();
        var gate = new Lock();
        void Append(string line)
        {
            lock (gate)
            {
                journal.WriteLine(line);
                if (++entries % 1024 == 0)
                {
                    journal.Flush();
                    Observe();
                }
            }
        }
        void Persist() => log.Flush(flushToDisk: true);
        var started = Stopwatch.GetTimestamp();
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, count),
                new ParallelOptions { MaxDegreeOfParallelism = concurrency }, async (index, token) =>
            {
                int gateway = index % nodes.Count;
                int length = mixed && index % 20 == 19 ? 2 * 1024 * 1024 : size;
                byte[] body = ArrayPool<byte>.Shared.Rent(length);
                string id = index.ToString(CultureInfo.InvariantCulture);
                int status = 0;
                string element = "";
                string hash = "";
                long sent = 0;
                try
                {
                    new Random(index).NextBytes(body.AsSpan(0, length));
                    BinaryPrimitives.WriteInt32LittleEndian(body, index);
                    hash = Convert.ToHexStringLower(SHA256.HashData(body.AsSpan(0, length)));
                    using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(nodes[gateway], "async-function/chaos/echo"));
                    request.Content = new ByteArrayContent(body, 0, length);
                    if (chunked) request.Headers.TransferEncodingChunked = true;
                    request.Headers.Add("X-Chaos-Id", id);
                    request.Headers.Add("X-Chaos-Sha256", hash);
                    sent = Stopwatch.GetTimestamp();
                    using var response = await client.SendAsync(request, token);
                    status = (int)response.StatusCode;
                    if (response.StatusCode != HttpStatusCode.Accepted ||
                        !response.Headers.TryGetValues("SlimFaas-Element-Id", out var ids) ||
                        !Guid.TryParseExact(ids.Single(), "D", out var queueId))
                        throw new InvalidDataException($"Invalid acceptance for {id}, HTTP {status}.");
                    element = queueId.ToString("D");
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(body);
                    long elapsed = Stopwatch.GetElapsedTime(sent).Ticks;
                    Append(FormattableString.Invariant($"{index},{gateway},{status},{element},{length},{hash},{elapsed},{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}"));
                }
            });
        }
        finally
        {
            Observe();
            await journal.FlushAsync();
            Persist();
        }
        await File.WriteAllTextAsync(Path.Combine(output, "fill-seconds"),
            Stopwatch.GetElapsedTime(started).TotalSeconds.ToString("R", CultureInfo.InvariantCulture));
        return 0;
    }
}
