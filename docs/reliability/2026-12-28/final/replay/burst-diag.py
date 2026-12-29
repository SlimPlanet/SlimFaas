"""Generate an instrumented benchmark copy. Never use this for acceptance."""

from pathlib import Path

p = Path("benchmarks/SlimFaas.Benchmarks/Application/BenchmarkRunner.cs")
s = p.read_text().replace(
    "await RunFocusedAsyncWorkloadsAsync(client, options)",
    "await RunFocusedAsyncWorkloadsAsync(client, options, journal)",
)
i = s.index(
    "        RunnerOptions options)",
    s.index("private static async Task<IReadOnlyList<AsyncWorkloadResult>> RunFocused"),
)
s = s[:i] + s[i:].replace(
    "        RunnerOptions options)",
    "        RunnerOptions options, SlimFaas.Benchmarking.RequestJournal? journal)",
    1,
)
i = s.index("        return results;", i)
s = (
    s[:i]
    + """        // A separate pool for the measured path keeps /metrics scrapes from warming a direct node.
        int run = options.Repetitions;
        foreach (var endpoint in new[] { options.SlimFaasUrl, options.NodeUrls[0] })
        foreach (bool preheat in new[] { false, true })
        {
            int connects = 0;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handler = new SocketsHttpHandler
            {
                MaxConnectionsPerServer = 128, PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2), UseProxy = false,
                ConnectCallback = async (context, token) =>
                {
                    var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream,
                        System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(context.DnsEndPoint, token);
                        if (Interlocked.Increment(ref connects) >= 64) ready.TrySetResult();
                        if (preheat) await ready.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                        return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            };
            using HttpMessageHandler transport = journal?.Wrap(handler) ?? handler;
            using var pool = new HttpClient(transport, disposeHandler: false);
            if (preheat)
                await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => pool.GetStringAsync(new Uri(endpoint, "ready"))));
            for (int repeat = 0; repeat < 2; repeat++)
            {
                int initial = connects;
                var burst = await RunFixedAsyncWorkloadAsync(client, options with { SlimFaasUrl = endpoint },
                    "burst", payload, 64, 1000, 0, ++run, pool);
                results.Add(burst);
                Console.WriteLine(FormattableString.Invariant($"POOL,{run},{endpoint.Port},{preheat},{repeat},{initial},{connects - initial}"));
            }
        }
"""
    + s[i:]
)
i = s.index(
    "        int repetition)", s.index("private static async Task<AsyncWorkloadResult> RunFixed")
)
s = s[:i] + s[i:].replace(
    "        int repetition)", "        int repetition, HttpClient? pool = null)", 1
)
i = s.index("            await Parallel.ForEachAsync(", i)
j = s.index("        }\n\n        TimeSpan elapsed", i)
s = (
    s[:i]
    + """            int ordinal = -1;
            var calls = new RequestSample[messages];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, messages),
                new ParallelOptions { MaxDegreeOfParallelism = concurrency },
                async (_, _) =>
                {
                    int order = Interlocked.Increment(ref ordinal);
                    RequestSample sample = await SendOneAsync(
                        pool ?? client, uri, loadShape, payload, concurrency, repetition, runId);
                    calls[order] = sample;
                    samples.Enqueue(sample);
                });
            ordered = calls;
"""
    + s[j:]
)
start = s.index(
    "        long started = Stopwatch.GetTimestamp();",
    s.index("private static async Task<AsyncWorkloadResult> RunFixed"),
)
s = s[:start] + "        RequestSample[]? ordered = null;\n" + s[start:]
i = s.index("        return new AsyncWorkloadResult(", start)
s = (
    s[:i]
    + """        if (ordered is not null)
            await File.WriteAllLinesAsync(Path.Combine(options.OutputDirectory, $"send-{repetition}.csv"),
                ordered.Select((r, i) => FormattableString.Invariant($"{i},{r.RequestId},{r.Success},{r.LatencyMilliseconds}")));

"""
    + s[i:]
)
p.write_text(s)
