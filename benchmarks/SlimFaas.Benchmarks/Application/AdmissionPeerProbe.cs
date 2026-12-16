using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SlimFaas;
using SlimFaas.Kubernetes;
using SlimData;
using SlimData.Commands;
using System.Collections.Immutable;

namespace SlimFaasBenchmark;

// Compares transport only. Both clients use the same reporter and polling
// schedule. The server and two gateways share one process on loopback.
internal static class AdmissionPeerProbe
{
    internal static async Task<int> RunAsync(CommandArguments args)
    {
        if (args.GetOptional("siblings") is not null)
            return MeasureCompletions(args.GetInt("siblings", 1000, 2, 2000), args.GetInt("rounds", 8, 1, 100));
        if (args.GetOptional("blocked-pods") is not null)
            return MeasureBlocked(args.GetInt("blocked-pods", 100, 1, 200), args.GetInt("rounds", 10, 1, 1000));
        if (args.GetOptional("leader-pods") is not null)
            return MeasureLeader(args.GetInt("leader-pods", 100, 1, 200), args.GetInt("rounds", 64, 4, 1000));
        if (args.GetOptional("expired") is not null)
            return MeasureExpiration(args.GetInt("expired", 1000, 1, 2000), args.GetInt("rounds", 8, 1, 100));
        if (args.GetOptional("saturated") is not null)
            return MeasureSaturation(args.GetInt("saturated", 100, 1, 200),
                args.GetInt("workers", 8, 1, 32), args.GetInt("rounds", 64, 4, 1000));
        if (args.GetOptional("samples") is not null)
            return await MeasureSamplesAsync(args.GetInt("samples", 5000, 1, 10000), args.GetInt("rounds", 8, 1, 100));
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

    // Isolate leader-side paging from HTTP and serialization. A separate publisher
    // replaces one additional sample while every page is being requested.
    private static async Task<int> MeasureSamplesAsync(int count, int rounds)
    {
        var state = new AdmissionState();
        string[] ids = Enumerable.Range(0, count).Select(i => $"pod-{i}").ToArray();
        int pages = (count + AdmissionReport.Limit - 1) / AdmissionReport.Limit;
        var ages = new List<double>(count * rounds);
        var publication = new List<double>(pages * rounds);
        long bytes = 0, sequence = 0;
        double elapsed = 0;
        var timeout = TimeSpan.FromSeconds(10);
        using var barrier = new Barrier(2);
        void Sync()
        {
            if (!barrier.SignalAndWait(timeout)) throw new TimeoutException("Sample publisher stalled.");
        }
        // Exclude the first refresh for JIT and initialization.
        var writer = Task.Run(() =>
        {
            for (int round = 0; round <= rounds; round++)
            for (int page = 0; page < pages; page++)
            {
                Sync();
                long start = Stopwatch.GetTimestamp();
                state.PublishLocal(new("busy", "writer", 1, 0, state.Now, 60000, 10, true, false));
                if (round > 0) publication.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                Sync();
            }
        });
        for (int round = 0; round <= rounds; round++)
        {
            // Publish the writer key last so every seeded pod fits in the fixed page budget.
            foreach (string id in ids)
                state.PublishLocal(new("seed", id, 1, 0, state.Now, 60000, 10, true, false));
            state.PublishLocal(new("busy", "writer", 1, 0, state.Now, 60000, 10, true, false));
            long cursor = 0;
            int received = 0;
            for (int page = 0; page < pages; page++)
            {
                var report = new AdmissionReport("gateway", [], 1, cursor, 1, ++sequence, state.Now, page == 0);
                Sync();
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                var result = state.Exchange(report, 1);
                if (round > 0)
                {
                    elapsed += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    bytes += GC.GetAllocatedBytesForCurrentThread() - before;
                }
                long now = state.Now;
                Sync();
                if (result.Ack != sequence || result.Cursor <= cursor || page + 1 < pages && !result.More)
                    throw new InvalidDataException("Cursor or acknowledgment mismatch.");
                cursor = result.Cursor;
                foreach (var sample in result.Samples)
                {
                    if (sample.Function == "busy") continue;
                    if (sample.Incarnation != ids[received++]) throw new InvalidDataException("Unexpected pod order.");
                    if (round > 0) ages.Add(now - sample.TimestampMs);
                }
            }
            if (received != count) throw new InvalidDataException("Missing pod sample.");
        }
        await writer;
        ages.Sort();
        publication.Sort();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Samples = count, Rounds = rounds, PagesPerRefresh = pages, Verified = ages.Count,
            ExchangeBytesPerRefresh = bytes / rounds, ExchangeMsPerRefresh = elapsed / rounds,
            AgeP95Ms = Statistics.Percentile(ages.ToArray(), .95), AgeP99Ms = Statistics.Percentile(ages.ToArray(), .99),
            PublishP99Ms = Statistics.Percentile(publication.ToArray(), .99)
        }));
        return 0;
    }

    // Exercise one real, ordered state-machine run. Only the protected timeouts
    // survive. Fixture construction, command encoding and verification are untimed.
    private static int MeasureCompletions(int count, int rounds)
    {
        const long now = 639000000000000000;
        int protectedAttempts = count;
        int visits = 0;
        var budget = new HttpBudget { Maximum = count + protectedAttempts };
        var fixture = new SlimDataState(ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
            ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty, ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
        var queue = IndexedQueue.Empty;
        var operations = new SlimDataBatchOperation[count];
        for (int i = 0; i < count + protectedAttempts; i++)
        {
            string id = $"job-{i}";
            long start = i < protectedAttempts ? now - 2 * TimeSpan.TicksPerSecond : now;
            var item = new QueueElement(default, id, start, 1, [], [new(start, "pop", reservedIp: "pod")], []);
            queue = queue.Set(item);
            string proof = HttpAdmissionStore.Proof("worker", item);
            budget.Awaiting.Add(id, "pending:" + proof);
            budget.Slots.Add(new("", "uid", "pod", proof, CountFromTicks: start + TimeSpan.TicksPerSecond));
            if (i < protectedAttempts) continue;
            operations[i - protectedAttempts] = new()
            {
                Kind = SlimDataBatchOperationKind.HttpAdmission, Key = "Queue:worker", RequestId = id,
                NowTicks = now + i, Value = MemoryPackPayload.Serialize(new HttpAdmissionMutation
                {
                    Action = HttpAdmissionAction.Response, Id = id, Function = "worker", Status = 200, ProofHash = proof
                })
            };
        }
        fixture.SetQueue("Queue:worker", queue);
        HttpAdmissionStore.Save(fixture, "worker", budget);
        DeadLetterStateMachine.Apply(new()
        {
            Action = DeadLetterAction.Policy, Function = "worker", NowTicks = now,
            Policy = new() { Enabled = false, MaxLength = 100, MaxAgeSeconds = 600 }
        }, fixture);
        long bytes = 0;
        double us = 0;
        for (int i = -2; i < rounds; i++)
        {
            var state = fixture.Fork();
            var results = new SlimDataBatchOperationResult[count];
            long before = GC.GetAllocatedBytesForCurrentThread();
            long begin = Stopwatch.GetTimestamp();
            int applied = HttpAdmissionStore.ApplyRun(operations, 0, results, state, out visits);
            if (i >= 0)
            {
                us += Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
                bytes += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            var saved = HttpAdmissionStore.Read(state.CapturePayload(), "worker")!;
            if (applied != count || results.Any(r => !r.Applied || r.ElementId != r.RequestId) ||
                visits != protectedAttempts || state.Queue("Queue:worker").Count != protectedAttempts ||
                saved.Slots.Count != protectedAttempts || saved.Awaiting.Count != protectedAttempts ||
                !saved.Slots.SequenceEqual(budget.Slots.Take(protectedAttempts)) ||
                state.Queue("Queue:worker").Items.Any(item => !item.IsTimeout(now) ||
                    !HttpAdmissionStore.PendingReturn(saved, item.Id)))
                throw new InvalidOperationException("Unexpected sibling completion or lost pending return");
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            siblings = count, rounds, protectedAttempts, expiryVisits = visits, microsecondsPerRun = us / rounds,
            allocatedBytesPerRun = bytes / rounds, allocatedBytesPerSuccess = bytes / (rounds * count)
        }));
        return 0;
    }

    private static int MeasureBlocked(int pods, int rounds)
    {
        const int waiters = 128;
        var state = new AdmissionState();
        var policy = new AdmissionPolicy { Sync = new(AdmissionMode.Local),
            Shared = new() { Rules = [new("max(depth)", 5, 1)] } };
        var replicas = Enumerable.Range(1, pods).Select(i =>
            new PodInformation($"pod-{i}", true, true, $"10.0.0.{i}", "worker", [80])
            {
                Uid = $"uid-{i}", Annotations = new Dictionary<string, string>
                {
                    ["prometheus.io/scrape"] = "true", ["prometheus.io/port"] = "9090"
                }
            }).ToArray();
        var function = new DeploymentInformation("worker", "default", replicas, new(), pods, EndpointReady: true,
            NumberParallelRequest: pods * 10, Admission: policy);
        var load = state.Load("worker");
        foreach (var pod in replicas)
        {
            string target = pod.MetricsTarget() ?? throw new InvalidOperationException("Missing metrics endpoint");
            state.Publish(new("worker", pod.Uid!, 1, 1, state.Now, 300000, 10, false, true, policy.Shared.Version, target));
        }
        for (int i = 0; i < waiters; i++)
            if (!load.TryWait(waiters)) throw new InvalidOperationException("Missing waiter");
        void Poll()
        {
            for (int i = 0; i < waiters; i++)
                if (load.TryStart(function, state, waiting: true) is not null)
                    throw new InvalidOperationException("Blocked pod selected");
        }
        Poll();
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < rounds; i++) Poll();
        double us = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        if (replicas.Any(p => state.Sample("worker", p.Uid!)?.Eligible != false))
            throw new InvalidOperationException("Stale blocked sample");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            blockedPods = pods, waiters, rounds, checks = (long)pods * waiters * rounds,
            allocatedBytes = bytes, microsecondsPerPoll = us / (rounds * waiters)
        }));
        return 0;
    }

    private static int MeasureLeader(int pods, int rounds)
    {
        const string name = "worker";
        var replicas = Enumerable.Range(1, pods).Select(i =>
            new PodInformation($"pod-{i}", true, true, $"10.0.0.{i}", name, [80]) { Uid = $"uid-{i}" }).ToArray();
        var function = new DeploymentInformation(name, "default", replicas, new(), pods, EndpointReady: true,
            NumberParallelRequest: pods * 10, Admission: new() { Sync = new(AdmissionMode.Strict) });
        var snapshot = new DeploymentsInformations([function], new(1, []), [])
            { PresentReplicaIds = replicas.Select(p => p.Uid!).ToHashSet(StringComparer.Ordinal) };
        var state = new AdmissionState();
        var policy = AdmissionWorker.Configuration(state, snapshot, function, null, 1)!;
        var budget = new HttpBudget { Term = 1, Revision = 1, Maximum = policy.Maximum, Pods = policy.Pods };
        foreach (var pod in policy.Pods)
            for (int i = 0; i < 10; i++)
                budget.Slots.Add(new("peer", pod.Incarnation, pod.Target, $"{pod.Incarnation}-{i}", CountFromTicks: 1));
        var first = new SlimDataPayload
        {
            KeyValues = ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty.Add(HttpAdmissionStore.Prefix + name,
                MemoryPackPayload.Serialize(budget))
        };
        budget.Slots[0] = budget.Slots[0] with { Owner = "replacement" };
        var second = first with { KeyValues = first.KeyValues.SetItem(HttpAdmissionStore.Prefix + name,
            MemoryPackPayload.Serialize(budget)) };
        void Pass(string mode, int i)
        {
            bool replaced = mode == "changed" && i % 2 == 0;
            var payload = replaced ? second : first;
            var view = mode == "decode" ? HttpAdmissionStore.Read(payload, name)! :
                AdmissionWorker.CurrentBudget(state, payload, name)!;
            if (view.Slots[0].Owner != (replaced ? "replacement" : "peer") ||
                AdmissionWorker.Configuration(state, snapshot, function, view, 1) is not null)
                throw new InvalidOperationException("Stale budget or unexpected configuration proposal");
        }
        foreach (string mode in new[] { "decode", "shared", "changed", "changed", "shared", "decode" })
        {
            for (int i = 0; i < 16; i++) Pass(mode, i);
            long before = GC.GetAllocatedBytesForCurrentThread();
            long begin = Stopwatch.GetTimestamp();
            for (int i = 0; i < rounds; i++) Pass(mode, i);
            double us = Stopwatch.GetElapsedTime(begin).TotalMicroseconds / rounds;
            long bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / rounds;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                leaderPods = pods, slots = budget.Maximum, mode, rounds, microsecondsPerPass = us, allocatedBytesPerPass = bytes
            }));
        }
        return 0;
    }

    private static int MeasureExpiration(int count, int rounds)
    {
        const long start = 639000000000000000;
        const long now = start + 2 * TimeSpan.TicksPerSecond;
        var budget = new HttpBudget { Maximum = count };
        var queue = IndexedQueue.Empty;
        for (int i = 0; i < count; i++)
        {
            string id = $"job-{i}";
            var item = new QueueElement(default, id, start, 1, [], [new(start, "pop", reservedIp: "pod")], []);
            queue = queue.Set(item);
            string proof = HttpAdmissionStore.Proof("worker", item);
            budget.Awaiting.Add(id, "pending:" + proof);
            budget.Slots.Add(new("", "uid", "pod", proof, CountFromTicks: start + TimeSpan.TicksPerSecond));
        }

        long Scan(bool indexed)
        {
            long inspections = 0;
            int protectedCount = 0;
            if (indexed)
            {
                (long At, long Ordinal)? cursor = null;
                do
                {
                    var page = queue.ExpiredPage(now, ref cursor, 32);
                    if (page.Count is 0 or > 32) throw new InvalidOperationException("Invalid expiry page");
                    foreach (var item in page)
                        if (item.IsFinished(now) && HttpAdmissionStore.PendingReturn(budget, item.Id)) protectedCount++;
                } while (cursor is not null);
            }
            else
            {
                foreach (var item in queue.Expired(now))
                {
                    if (!item.IsFinished(now) || !budget.Awaiting.TryGetValue(item.Id, out var proof)) continue;
                    foreach (var slot in budget.Slots)
                    {
                        inspections++;
                        if (slot.Uncertain || slot.Owner.Length != 0 || !proof.AsSpan("pending:".Length).SequenceEqual(slot.Id)) continue;
                        protectedCount++;
                        break;
                    }
                }
            }
            if (protectedCount != count) throw new InvalidOperationException("Missing protected attempts");
            return inspections;
        }

        Scan(false);
        Scan(true);
        foreach (bool indexed in new[] { false, true, true, false })
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long begin = Stopwatch.GetTimestamp();
            long inspections = 0;
            for (int i = 0; i < rounds; i++) inspections += Scan(indexed);
            double us = Stopwatch.GetElapsedTime(begin).TotalMicroseconds / rounds;
            long bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / rounds;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                expired = count, rounds, indexed, slotInspections = inspections / rounds,
                proofLookups = indexed ? count : 0, pages = indexed ? (count + 31) / 32 : 1,
                allocationBytesPerScan = bytes, microsecondsPerScan = us
            }));
        }
        return 0;
    }

    // Reproduce the old per-pod lookup and the current selection on the same
    // serialized follower view. No request should reach Raft in either arm.
    private static int MeasureSaturation(int pods, int workers, int rounds)
    {
        const string name = "worker";
        var replicas = Enumerable.Range(1, pods).Select(i =>
            new PodInformation($"pod-{i}", true, true, $"10.0.0.{i}", name, [80]) { Uid = $"uid-{i}" }).ToArray();
        var function = new DeploymentInformation(name, "default", replicas, new(), pods, EndpointReady: true,
            NumberParallelRequest: pods * 10, Admission: new() { Sync = new(AdmissionMode.Strict) });
        var state = new AdmissionState();
        var load = state.Load(name);
        var budget = new HttpBudget
        {
            Maximum = pods * 10,
            Pods = replicas.Select(p => new PodBudget(Proxy.RoutingTarget(p), p.Uid!, 10, true, true)).ToArray()
        };
        foreach (var pod in budget.Pods)
            for (int i = 0; i < 10; i++)
                budget.Slots.Add(new("peer", pod.Incarnation, pod.Target, $"{pod.Incarnation}-{i}"));
        var image = new SlimDataPayload
        {
            KeyValues = ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty.Add(HttpAdmissionStore.Prefix + name,
                MemoryPackPayload.Serialize(budget)),
            Hashsets = ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty
        };
        // Change a slot without changing the policy revision. The alternating
        // single-reader control must decode on every transition.
        budget.Slots[0] = budget.Slots[0] with { Owner = "replacement" };
        var changed = image with { KeyValues = image.KeyValues.SetItem(HttpAdmissionStore.Prefix + name,
            MemoryPackPayload.Serialize(budget)) };
        void Select(string mode, int i)
        {
            bool alternate = mode == "changed" && i % 2 == 0;
            var payload = alternate ? changed : image;
            var view = mode is "shared" or "changed"
                ? load.ReadBudget(payload, name)!.Budget : HttpAdmissionStore.Read(payload, name)!;
            if (view.Slots[0].Owner != (alternate ? "replacement" : "peer"))
                throw new InvalidOperationException("Stale follower view");
            long now = DateTime.UtcNow.Ticks;
            if (mode == "legacy")
            {
                if (load.TryStart(function, state, p =>
                {
                    var policy = view.Pods.FirstOrDefault(b => b.Incarnation == AdmissionState.Identity(p));
                    return policy is { Sync: true } && policy.Target == Proxy.RoutingTarget(p) &&
                        HttpAdmissionStore.Available(image, name, view, policy, now) > 0;
                }) is not null) throw new InvalidOperationException("Unexpected legacy grant");
            }
            else if (HttpAdmission.Candidates(payload, name, view, now, false).Count != 0)
                throw new InvalidOperationException("Unexpected candidate grant");
        }

        string[] modes = workers == 1 ? ["legacy", "decode", "shared", "changed"] : ["legacy", "decode", "shared"];
        foreach (string mode in modes)
            for (int i = 0; i < 32; i++) Select(mode, i);
        foreach (string mode in modes.Concat(modes.Reverse()))
        {
            using var start = new Barrier(workers + 1);
            var durations = new double[workers * rounds];
            long allocated = 0;
            var tasks = Enumerable.Range(0, workers).Select(worker => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < rounds; i++)
                {
                    long begin = Stopwatch.GetTimestamp();
                    Select(mode, i);
                    durations[worker * rounds + i] = Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
                }
                Interlocked.Add(ref allocated, GC.GetAllocatedBytesForCurrentThread() - before);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            start.SignalAndWait();
            Task.WaitAll(tasks);
            Array.Sort(durations);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                pods, slots = budget.Maximum, workers, rounds, mode, baseline = mode == "legacy", rejections = durations.Length,
                allocationBytesPerSelection = allocated / durations.Length,
                p50Us = durations[durations.Length / 2], p99Us = durations[(int)(durations.Length * .99)]
            }));
        }
        return 0;
    }
}
