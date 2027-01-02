using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Cryptography;

namespace SlimFaasBenchmark;

internal static class AdmissionRunner
{
    private static readonly byte[] ChatTrailer = "data: [DONE]\n\n"u8.ToArray();
    private static readonly byte[] EventTrailer = "data: done\n\n"u8.ToArray();
    private sealed record Observation(int Id, string Route, int Status, double Latency, double? FirstByte, string? Error, string? QueueId,
        int Node, double StartedMs, double? HeadersMs, double? FirstEventMs, double? EventGapMs);

    // Keep each of the four mixed routes at 80/10/10 over the three gateways.
    internal static int NodeIndex(int index, int nodes, bool skewed) =>
        skewed ? (index / 4 % 10) switch { 8 => 1, 9 => 2, _ => 0 } : index % nodes;

    internal static string[] Routes(string scenario, string function, bool direct, int streamDelayMs = 50)
    {
        string prefix = direct ? "" : $"function/{function}/";
        string hello = prefix + "hello/admission";
        string events = prefix + "tour/events?delay=" + streamDelayMs.ToString(CultureInfo.InvariantCulture);
        string chat = prefix + "v1/chat/completions?delay=" + streamDelayMs.ToString(CultureInfo.InvariantCulture);
        return scenario switch
        {
            "warm" => [hello],
            "sse" => [events],
            "chat" => [chat],
            "streaming" => [hello, events, chat],
            "mixed" when !direct => [hello, events, chat, $"async-function/{function}/compute"],
            _ => throw new ArgumentException("Expected warm, sse, chat, streaming or mixed. Mixed requires gateways.")
        };
    }

    internal static async Task<int> RunAsync(CommandArguments args)
    {
        string scenario = args.Get("scenario", "mixed");
        string? mode = args.GetOptional("mode");
        if (mode is not (null or "Default" or "Local" or "Strict"))
            throw new ArgumentException("Expected Default, Local or Strict.");
        Uri? direct = args.GetOptional("direct-url") is { } url ? new Uri(url.TrimEnd('/') + "/") : null;
        var nodes = args.GetUriList("node-urls", "http://127.0.0.1:30021,http://127.0.0.1:30022,http://127.0.0.1:30023");
        string distribution = args.Get("distribution", "balanced");
        bool skewed = distribution == "skewed";
        if (distribution != "balanced" && (!skewed || nodes.Count != 3))
            throw new ArgumentException("Expected balanced or skewed (three gateways required for skewed).");
        int warmup = args.GetInt("warmup-messages", 0, 0, 100000);
        string function = Uri.EscapeDataString(args.Get("function", "fibonacci2"));
        int streamDelay = args.GetInt("stream-delay-ms", 50, 0, 30000);
        int rate = args.GetInt("requests-per-second", 0, 0, 1000000);
        string[] routes = Routes(scenario, function, direct is not null, streamDelay);
        int repetition = args.GetInt("repetition", 1, 1, 1000);
        int count = args.GetInt("messages", 200, 1, 1000000);
        int concurrency = args.GetInt("concurrency", 16, 1, 1024);
        string output = Path.GetFullPath(args.Get("output", "artifacts/admission"));
        Directory.CreateDirectory(output);
        string destination = Path.Combine(output, "admission.json");
        if (Path.Exists(destination)) throw new ArgumentException("Output already contains admission.json. Use a fresh directory.");
        string? receipts = args.GetOptional("receipts");
        if (receipts is not null && (scenario != "mixed" || count < 4))
            throw new ArgumentException("Receipts require a mixed workload with at least four messages.");
        string run = $"admission-{Guid.NewGuid():N}";
        byte[] payload = """{"input":10,"stream":true}"""u8.ToArray();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var samples = new ConcurrentQueue<Observation>();
        Task SendAsync(int size, string prefix, long origin) =>
            Parallel.ForEachAsync(Enumerable.Range(0, size),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = deadline.Token },
            async (index, token) =>
            {
                if (rate > 0)
                {
                    var remaining = TimeSpan.FromSeconds((double)index / rate) - Stopwatch.GetElapsedTime(origin);
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token);
                }
                int node = direct is null ? NodeIndex(scenario == "streaming" ? index / 3 : index, nodes.Count, skewed) : 0;
                double? headers = null;
                string route = routes[index % routes.Length];
                long start = Stopwatch.GetTimestamp();
                double? first = null;
                double? firstEvent = null;
                double? eventGap = null;
                string? error = null;
                string? queueId = null;
                int status = 0;
                try
                {
                    bool queued = route.StartsWith("async-", StringComparison.Ordinal);
                    bool chat = route.Contains("chat/completions", StringComparison.Ordinal);
                    using var request = new HttpRequestMessage(queued || chat ? HttpMethod.Post : HttpMethod.Get,
                        new Uri(direct ?? nodes[node], route));
                    if (queued && receipts is not null)
                    {
                        request.Headers.Add("X-Chaos-Id", $"{prefix}-{index}");
                        request.Content = new ByteArrayContent(payload);
                        request.Content.Headers.ContentType = new("application/json");
                    }
                    else if (queued || chat) request.Content = JsonContent.Create(new { input = 10, stream = true });
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                    headers = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    status = (int)response.StatusCode;
                    if (response.StatusCode != (queued ? HttpStatusCode.Accepted : HttpStatusCode.OK))
                        throw new InvalidDataException("Unexpected HTTP status.");
                    if (queued && receipts is not null) queueId = response.Headers.GetValues("SlimFaas-Element-Id").Single();
                    await using var body = await response.Content.ReadAsStreamAsync(token);
                    byte[] buffer = new byte[4096];
                    int read = await body.ReadAsync(buffer, token);
                    if (read > 0) first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (scenario == "streaming")
                    {
                        (firstEvent, eventGap) = await CheckResponseAsync(body, buffer, read, chat, route == routes[0], start, token);
                    }
                    else if (chat || route.Contains("tour/events", StringComparison.Ordinal))
                        await ValidateStreamAsync(body, buffer, read, chat, token);
                    else
                        await body.CopyToAsync(Stream.Null, token);
                    if (!queued && first is null) throw new InvalidDataException("Missing response body.");
                }
                catch (Exception ex) when (!token.IsCancellationRequested) { error = ex.Message; }
                samples.Enqueue(new(index, route, status, Stopwatch.GetElapsedTime(start).TotalMilliseconds, first, error, queueId,
                    node, Stopwatch.GetElapsedTime(origin, start).TotalMilliseconds, headers, firstEvent, eventGap));
            });

        if (warmup > 0)
        {
            await SendAsync(warmup, run + "-warmup", Stopwatch.GetTimestamp());
            if (scenario == "mixed") await FeatureRunner.WaitForWebSocketQueueToDrainAsync(client, nodes, deadline.Token);
            if (samples.Any(sample => sample.Error is not null))
                throw new InvalidOperationException("The admission warm-up recorded failed requests.");
            samples.Clear();
        }
        await using var monitor = await ClusterResourceMonitor.StartAsync(client, nodes);
        var before = await ReadCountersAsync(client, nodes, deadline.Token);
        var startedUtc = DateTimeOffset.UtcNow;
        long started = Stopwatch.GetTimestamp();
        await SendAsync(count, run, started);
        double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        if (scenario == "mixed")
        {
            // Require a diagnostics refresh before treating a zero queue as drained.
            await FeatureRunner.WaitForWebSocketQueueToDrainAsync(client, nodes, deadline.Token);
        }
        var successful = samples.Where(s => s.Error is null).ToArray();
        var resources = await monitor.CompleteAsync(successful.Length);
        var after = await ReadCountersAsync(client, nodes, deadline.Token);
        var delta = after.ToDictionary(p => p.Key, p => p.Value - before.GetValueOrDefault(p.Key));
        var latency = successful.Select(s => s.Latency).Order().ToArray();
        var firstBytes = successful.Where(s => s.FirstByte.HasValue && (scenario != "mixed" || s.Route.Contains("/events", StringComparison.Ordinal) ||
            s.Route.Contains("/completions", StringComparison.Ordinal))).Select(s => s.FirstByte!.Value).Order().ToArray();
        FeatureReceipts? evidence = null;
        bool? integrity = null;
        if (receipts is not null)
        {
            var accepted = successful.Where(x => x.QueueId is not null)
                .Select(x => new FeatureSample($"{run}-{x.Id}", 0, x.Latency, x.FirstByte, x.QueueId, null)).ToArray();
            evidence = FeatureRunner.ReadReceipts(receipts, accepted, "http-async", [Uri.UnescapeDataString(function)],
                payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));
            integrity = successful.Length == count && accepted.Length == count / 4 && evidence.Missing.Count == 0 &&
                        evidence.Duplicates.Count == 0 && evidence.Corrupt.Count == 0 &&
                        accepted.Select(x => x.QueueId).Distinct(StringComparer.Ordinal).Count() == accepted.Length;
        }
        var result = new
        {
            Repetition = repetition, Build = args.GetOptional("build"), Mode = mode, DirectUrl = direct,
            Scenario = scenario, Count = count, Concurrency = concurrency, Nodes = nodes, Seconds = seconds,
            StreamDelayMs = streamDelay, RequestsPerSecondTarget = rate,
            Distribution = distribution, WarmupMessages = warmup, StartedUtc = startedUtc,
            Failures = count - successful.Length, RequestsPerSecond = successful.Length / seconds,
            P95Ms = latency.Length == 0 ? (double?)null : Statistics.Percentile(latency, .95),
            P99Ms = latency.Length == 0 ? (double?)null : Statistics.Percentile(latency, .99),
            TtfbP99Ms = firstBytes.Length == 0 ? (double?)null : Statistics.Percentile(firstBytes, .99),
            WaitP95UpperMs = Bucket(delta, .95), WaitP99UpperMs = Bucket(delta, .99),
            CountersBefore = before, CountersAfter = after, Counters = delta, Resources = resources, Samples = samples,
            Run = run, Receipts = evidence, Integrity = integrity
        };
        await PublishAsync(destination, JsonSerializer.Serialize(result), deadline.Token);
        return result.Failures == 0 && integrity != false ? 0 : 1;
    }

    internal static async Task PublishAsync(string destination, string json, CancellationToken token)
    {
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, json, token);
            File.Move(temporary, destination, overwrite: false);
        }
        finally { File.Delete(temporary); }
    }

    // Exact byte contracts of the demo workload. Historical admission runs keep their original validator.
    private static readonly byte[] Hello = "Hello admission!"u8.ToArray();
    private static readonly byte[] Events = "event: ready\ndata: hello\n\ndata: done\n\n"u8.ToArray();
    private static readonly byte[] Chat = System.Text.Encoding.UTF8.GetBytes("data: {\"id\":\"chatcmpl-demo\",\"object\":\"chat.completion.chunk\"," +
        "\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"}}]}\n\ndata: [DONE]\n\n");

    internal static async Task<(double? First, double? Gap)> CheckResponseAsync(Stream body, byte[] buffer,
        int read, bool chat, bool hello, long start, CancellationToken token)
    {
        byte[] expected = hello ? Hello : chat ? Chat : Events;
        int prefix = expected.Length - (chat ? ChatTrailer.Length : EventTrailer.Length);
        double? first = null;
        double? gap = null;
        int offset = 0;
        while (read > 0)
        {
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (read > expected.Length - offset || !expected.AsSpan(offset, read).SequenceEqual(buffer.AsSpan(0, read)))
                throw new InvalidDataException("Out-of-order or invalid demo response.");
            offset += read;
            if (!hello && offset >= prefix) first ??= elapsed;
            if (offset == expected.Length) gap = elapsed - first;
            read = await body.ReadAsync(buffer, token);
        }
        if (offset != expected.Length) throw new InvalidDataException("Incomplete demo response.");
        return (first, gap);
    }

    internal static async Task ValidateStreamAsync(Stream body, byte[] buffer, int read, bool chat, CancellationToken token)
    {
        ReadOnlyMemory<byte> marker = chat ? ChatTrailer : EventTrailer;
        // Keep only the possible trailer across reads, including the first timed read.
        int retained = 0;
        while (read > 0)
        {
            int length = retained + read;
            retained = Math.Min(length, marker.Length);
            buffer.AsSpan(length - retained, retained).CopyTo(buffer);
            read = await body.ReadAsync(buffer.AsMemory(retained), token);
        }
        if (!buffer.AsSpan(0, retained).SequenceEqual(marker.Span))
            throw new InvalidDataException("Stream ended without its completion event.");
    }

    private static double? Bucket(Dictionary<string, double> counters, double percentile)
    {
        double count = counters.GetValueOrDefault("slimfaas_admission_wait_count");
        if (count <= 0) return null;
        return counters.Where(p => p.Key.StartsWith("slimfaas_admission_wait_bucket{le=\"", StringComparison.Ordinal) &&
                p.Value >= count * percentile && !p.Key.Contains("+Inf", StringComparison.Ordinal))
            .Select(p => (double?)double.Parse(p.Key.Split('"')[1], CultureInfo.InvariantCulture)).Min();
    }

    internal static async Task<Dictionary<string, double>> ReadCountersAsync(HttpClient client,
        IReadOnlyList<Uri> nodes, CancellationToken token)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            string metrics = await client.GetStringAsync(new Uri(node, "metrics"), token);
            foreach (var line in metrics.Split('\n'))
            {
                if (!line.StartsWith("slimfaas_admission_", StringComparison.Ordinal) &&
                    !line.StartsWith("slimfaas_activity_", StringComparison.Ordinal) &&
                    !line.StartsWith("slimdata_raft_local_apply_lag ", StringComparison.Ordinal) &&
                    !line.StartsWith("system_runtime_dotnet_gc_", StringComparison.Ordinal) &&
                    !line.StartsWith("slimdata_wal_bytes_since_snapshot ", StringComparison.Ordinal) &&
                    !line.StartsWith("slimdata_command_batch_last_", StringComparison.Ordinal) &&
                    !line.StartsWith("slimdata_command_batch_raft_total ", StringComparison.Ordinal) &&
                    !line.StartsWith("slimdata_state_queue_items ", StringComparison.Ordinal) &&
                    !line.StartsWith("slimdata_command_batch_operations_total ", StringComparison.Ordinal)) continue;
                int boundary = line.LastIndexOf(' ', StringComparison.Ordinal);
                if (boundary < 0 || !double.TryParse(line.AsSpan(boundary + 1), CultureInfo.InvariantCulture, out double value))
                    continue;
                string key = line[..boundary];
                result[key] = result.GetValueOrDefault(key) + value;
            }
        }
        return result;
    }
}
