using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SlimFaas;

namespace SlimFaasBenchmark;

// Compares transport only. Both clients use the same reporter and polling
// schedule. The server and two gateways share one process on loopback.
internal static class AdmissionPeerProbe
{
    internal static async Task<int> RunAsync(CommandArguments args)
    {
        bool duplex = args.Get("mode", "poll") switch
        {
            "poll" => false, "duplex" => true, _ => throw new ArgumentException("Expected poll or duplex.")
        };
        int rounds = args.GetInt("rounds", 40, 4, 1000);
        int divisor = args.GetInt("speedup", 1, 1, 100);
        var leader = new AdmissionState();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = limit.Token;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0,
            listen => listen.Protocols = duplex ? HttpProtocols.Http2 : HttpProtocols.Http1));
        await using var app = builder.Build();
        int requests = 0;
        app.MapPost("/", async (HttpContext context) =>
        {
            Interlocked.Increment(ref requests);
            if (duplex) await context.Response.Body.FlushAsync(token);
            using var input = new StreamReader(context.Request.Body, leaveOpen: true);
            while (await input.ReadLineAsync(token) is { } line)
            {
                var report = JsonSerializer.Deserialize(line, AdmissionJson.Default.AdmissionReport)!;
                var reply = leader.Exchange(report, 1);
                await context.Response.WriteAsync(JsonSerializer.Serialize(reply, AdmissionJson.Default.AdmissionSnapshot) + "\n", token);
                await context.Response.Body.FlushAsync(token);
            }
        });
        await app.StartAsync(token);
        var uri = new Uri(app.Urls.Single());
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long allocated = GC.GetTotalAllocatedBytes(true);
        var start = Stopwatch.GetTimestamp();
        var observations = await Task.WhenAll(FollowerAsync("a"), FollowerAsync("b"));
        var times = observations.SelectMany(x => x.Latency).Order().ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            duplex, rounds, divisor, requests, messages = times.Length, payload = observations.Sum(x => x.Bytes),
            elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds, cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds,
            allocated = GC.GetTotalAllocatedBytes(true) - allocated, rss = process.WorkingSet64,
            p95 = Statistics.Percentile(times, .95), p99 = Statistics.Percentile(times, .99)
        }));
        await app.StopAsync(token);
        return 0;

        async Task<(long Bytes, List<double> Latency)> FollowerAsync(string node)
        {
            using var handler = new SocketsHttpHandler { UseProxy = false };
            using var client = new HttpClient(handler, disposeHandler: false);
            var follower = new AdmissionState();
            var history = new HistoryHttpMemoryService();
            var reporter = new AdmissionReporter();
            for (int i = 0; i < 100; i++) follower.Load($"function-{i}").StartDefault();
            var input = Channel.CreateBounded<byte[]>(1);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new Pages(input.Reader), Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            using var response = duplex ? await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token) : null;
            using var replies = response is null ? null : new StreamReader(await response.Content.ReadAsStreamAsync(token));
            long bytes = 0;
            List<double> latency = [];
            for (int i = 0; i < rounds; i++)
            {
                if (i % 8 == 2) follower.Load("busy").StartDefault();
                if (i % 8 == 6) follower.Load("busy").Finish("");
                var page = reporter.Next(follower, history, node, 1);
                var body = JsonSerializer.SerializeToUtf8Bytes(page, AdmissionJson.Default.AdmissionReport);
                long before = Stopwatch.GetTimestamp();
                string raw;
                if (replies is null)
                {
                    using var content = new ByteArrayContent(body);
                    using var result = await client.PostAsync(uri, content, token);
                    result.EnsureSuccessStatusCode();
                    raw = (await result.Content.ReadAsStringAsync(token)).TrimEnd();
                }
                else
                {
                    await input.Writer.WriteAsync(body, token);
                    raw = await replies.ReadLineAsync(token) ?? throw new EndOfStreamException();
                }
                var answer = JsonSerializer.Deserialize(raw, AdmissionJson.Default.AdmissionSnapshot)!;
                if (answer.Ack != page.Sequence) throw new InvalidDataException("Peer sequence gap.");
                latency.Add(Stopwatch.GetElapsedTime(before).TotalMilliseconds);
                bytes += body.Length + Encoding.UTF8.GetByteCount(raw);
                int delay = reporter.Accept(page, answer);
                await Task.Delay(delay / divisor, token);
            }
            input.Writer.Complete();
            if (replies is not null && await replies.ReadLineAsync(token) is not null)
                throw new InvalidDataException("Unexpected trailing frame.");
            return (bytes, latency);
        }
    }

    private sealed class Pages(ChannelReader<byte[]> reader) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            await stream.FlushAsync(token);
            await foreach (var page in reader.ReadAllAsync(token))
            {
                await stream.WriteAsync(page, token);
                await stream.WriteAsync("\n"u8.ToArray(), token);
                await stream.FlushAsync(token);
            }
        }
    }
}
