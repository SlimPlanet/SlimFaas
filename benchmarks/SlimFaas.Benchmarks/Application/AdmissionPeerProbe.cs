using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Connections;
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
        string transport = args.Get("mode", "poll");
        bool duplex = transport == "duplex";
        var protocol = transport switch
        {
            "poll" => HttpProtocols.Http1,
            "h2" or "duplex" => HttpProtocols.Http2,
            _ => throw new ArgumentException("Expected poll, h2 or duplex.")
        };
        int rounds = args.GetInt("rounds", 40, 4, 1000);
        int divisor = args.GetInt("speedup", 1, 1, 100);
        var leader = new AdmissionState();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = limit.Token;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var wire = new Wire();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listen =>
        {
            listen.Protocols = protocol;
            listen.Use(next => connection =>
            {
                connection.Transport = new MeteredPipe(connection.Transport, wire);
                return next(connection);
            });
        }));
        await using var app = builder.Build();
        int requests = 0;
        var connections = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        app.MapPost("/internal/admission", async (HttpContext context) =>
        {
            connections.TryAdd(context.Connection.Id, context.Request.Protocol);
            Interlocked.Increment(ref requests);
            if (!duplex)
            {
                var page = await context.Request.ReadFromJsonAsync(AdmissionJson.Default.AdmissionReport, token);
                await context.Response.WriteAsJsonAsync(leader.Exchange(page!, 1), AdmissionJson.Default.AdmissionSnapshot, cancellationToken: token);
                return;
            }
            await context.Response.Body.FlushAsync(token);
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
        double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        var times = observations.SelectMany(x => x.Latency.Skip(1)).Order().ToArray();
        string negotiated = protocol == HttpProtocols.Http1 ? "HTTP/1.1" : "HTTP/2";
        if (connections.Count != 2 || connections.Values.Any(v => v != negotiated) ||
            requests != (duplex ? 2 : 2 * rounds)) throw new InvalidDataException("Unexpected protocol or pool reuse.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            transport, negotiated, pooledConnections = connections.Count, poolLifetime = "infinite", rounds, divisor, requests,
            messages = rounds * 2, payload = observations.Sum(x => x.Bytes), wireBytes = wire.Read + wire.Written,
            elapsed, cpuMs, allocated, rss = process.WorkingSet64,
            coldMs = observations.Select(x => x.Latency[0]).ToArray(),
            warmPages = times.Length, warmP50 = Statistics.Percentile(times, .5),
            warmP95 = Statistics.Percentile(times, .95), warmP99 = Statistics.Percentile(times, .99)
        }));
        await app.StopAsync(token);
        return 0;

        async Task<(long Bytes, List<double> Latency)> FollowerAsync(string node)
        {
            using var handler = AdmissionWorker.CreateHandler(Timeout.InfiniteTimeSpan);
            using var client = new HttpClient(handler, disposeHandler: false);
            var follower = new AdmissionState();
            var history = new HistoryHttpMemoryService();
            var reporter = new AdmissionReporter();
            for (int i = 0; i < 100; i++) follower.Load($"function-{i}").StartDefault();
            var input = Channel.CreateBounded<byte[]>(1);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(uri, "/internal/admission"))
            {
                Content = new Pages(input.Reader), Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            long bytes = 0;
            List<double> latency = [];
            long cold = Stopwatch.GetTimestamp();
            using var response = duplex ? await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token) : null;
            response?.EnsureSuccessStatusCode();
            using var replies = response is null ? null : new StreamReader(await response.Content.ReadAsStreamAsync(token));
            for (int i = 0; i < rounds; i++)
            {
                long before = i == 0 ? cold : Stopwatch.GetTimestamp();
                if (i % 8 == 2) follower.Load("busy").StartDefault();
                if (i % 8 == 6) follower.Load("busy").Finish("");
                var page = reporter.Next(follower, history, node, 1);
                var body = JsonSerializer.SerializeToUtf8Bytes(page, AdmissionJson.Default.AdmissionReport);
                byte[] raw;
                if (replies is null) raw = await AdmissionWorker.PostAsync(client, uri, body, token);
                else
                {
                    await input.Writer.WriteAsync(body, token);
                    raw = Encoding.UTF8.GetBytes(await replies.ReadLineAsync(token) ?? throw new EndOfStreamException());
                }
                var answer = JsonSerializer.Deserialize(raw, AdmissionJson.Default.AdmissionSnapshot)!;
                if (answer.Term != page.Term || answer.Ack != page.Sequence || answer.Cursor < page.Cursor)
                    throw new InvalidDataException("Peer sequence gap.");
                int delay = reporter.Accept(page, answer);
                latency.Add(Stopwatch.GetElapsedTime(before).TotalMilliseconds);
                bytes += body.Length + raw.Length;
                if (i + 1 < rounds) await Task.Delay(delay / divisor, token);
            }
            input.Writer.Complete();
            if (replies is not null && await replies.ReadLineAsync(token) is not null)
                throw new InvalidDataException("Unexpected trailing frame.");
            return (bytes, latency);
        }
    }

    // Meter the Kestrel transport below HTTP parsing, including h2c discovery,
    // framing and headers. Count consumed bytes exactly once across partial reads.
    private sealed class Wire
    {
        internal long Read;
        internal long Written;
    }

    private sealed class MeteredPipe(IDuplexPipe pipe, Wire wire) : IDuplexPipe
    {
        public PipeReader Input { get; } = new Reader(pipe.Input, wire);
        public PipeWriter Output { get; } = new Writer(pipe.Output, wire);
    }

    private sealed class Reader(PipeReader inner, Wire wire) : PipeReader
    {
        private ReadOnlySequence<byte> _buffer;
        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            Interlocked.Add(ref wire.Read, _buffer.Slice(0, consumed).Length);
            inner.AdvanceTo(consumed, examined);
        }
        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            var result = await inner.ReadAsync(cancellationToken);
            _buffer = result.Buffer;
            return result;
        }
        public override bool TryRead(out ReadResult result)
        {
            if (!inner.TryRead(out result)) return false;
            _buffer = result.Buffer;
            return true;
        }
    }

    private sealed class Writer(PipeWriter inner, Wire wire) : PipeWriter
    {
        public override void Advance(int bytes)
        {
            inner.Advance(bytes);
            Interlocked.Add(ref wire.Written, bytes);
        }
        public override bool CanGetUnflushedBytes => inner.CanGetUnflushedBytes;
        public override long UnflushedBytes => inner.UnflushedBytes;
        public override void CancelPendingFlush() => inner.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
            inner.FlushAsync(cancellationToken);
        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);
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
        int visits = 0, decoded = 0, written = 0;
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
            queue = queue.Set(item).Protect(item.Id);
            string proof = HttpAdmissionStore.Proof("worker", item);
            budget.SetContract(id, "pending:" + proof);
            budget.SetTransport(new("", "uid", "pod", proof, CountFromTicks: start + TimeSpan.TicksPerSecond));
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
        foreach (int width in new[] { count, 128 }.Distinct())
        {
            var groups = operations.Chunk(width).ToArray();
            long bytes = 0;
            double us = 0;
            for (int i = -2; i < rounds; i++)
            {
                var state = fixture.Fork();
                var results = groups.Select(group => new SlimDataBatchOperationResult[group.Length]).ToArray();
                visits = decoded = written = 0;
                long before = GC.GetAllocatedBytesForCurrentThread();
                long begin = Stopwatch.GetTimestamp();
                for (int j = 0; j < groups.Length; j++)
                {
                    if (HttpAdmissionStore.ApplyRun(groups[j], 0, results[j], state, out int inspected, out int reads, out int bytesWritten) != groups[j].Length)
                        throw new InvalidOperationException("Incomplete drain");
                    visits += inspected;
                    decoded += reads;
                    written += bytesWritten;
                }
                if (i >= 0)
                {
                    us += Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
                    bytes += GC.GetAllocatedBytesForCurrentThread() - before;
                }
                var saved = HttpAdmissionStore.Read(state.CapturePayload(), "worker")!;
                if (results.SelectMany(r => r).Any(r => !r.Applied || r.ElementId != r.RequestId) ||
                    visits != 0 || state.Queue("Queue:worker").Count != protectedAttempts ||
                    saved.Transports.Count != protectedAttempts || saved.Contracts.Count != protectedAttempts ||
                    saved.Slots.Any(slot => budget.Transport(slot.Id) != slot) ||
                    state.Queue("Queue:worker").Items.Any(item => !item.IsTimeout(now) ||
                        !HttpAdmissionStore.PendingReturn(saved, item.Id)))
                    throw new InvalidOperationException("Unexpected sibling completion or lost pending return");
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                siblings = count, rounds, width, groups = groups.Length, protectedAttempts, expiryVisits = visits, contractsDecoded = decoded, bytesRewritten = written,
                microsecondsPerDrain = us / rounds, allocatedBytesPerDrain = bytes / rounds,
                allocatedBytesPerSuccess = bytes / (rounds * count)
            }));
        }
        MeasureReservations(count, rounds);
        return 0;
    }

    private static void MeasureReservations(int count, int rounds)
    {
        const long now = 639000000000000000;
        const long start = now - TimeSpan.TicksPerSecond;
        const string key = "Queue:worker";
        var fixture = new SlimDataState(ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
            ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty, ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
        var budget = new HttpBudget();
        var queue = IndexedQueue.Empty;
        for (int i = 0; i < count; i++)
        {
            var item = new QueueElement(default, $"job-{i}", start, 1, [], [new(start, "old", reservedIp: "pod")], []);
            queue = queue.Set(item).Protect(item.Id);
            budget.SetContract(item.Id, "filtered:" + HttpAdmissionStore.Proof("worker", item));
        }
        int visits = 0;
        queue = queue.Set(new QueueElement(default, "ready", now, 1, [], [], [])).ObserveExpiryVisits(() => visits++);
        if (queue.Expired(now).Count() != count || visits != count)
            throw new InvalidOperationException("Expiry observer missed the protected fixture.");
        fixture.SetQueue(key, queue);
        HttpAdmissionStore.Save(fixture, "worker", budget);
        var proposals = Enumerable.Range(0, 32).Select(i => new HttpAdmissionMutation
        {
            Action = HttpAdmissionAction.DequeueFiltered, Function = "worker", Term = 1, Id = $"new-{i}",
            Maximum = 2, Pods = [new("pod", "uid", 1, false, true)]
        }).ToArray();
        long bytes = 0;
        double us = 0;
        int accepted = 0;
        for (int round = -2; round < rounds; round++)
        {
            var state = fixture.Fork();
            visits = accepted = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            long begin = Stopwatch.GetTimestamp();
            foreach (var proposal in proposals)
            {
                var result = new SlimDataBatchOperationResult();
                HttpAdmissionStore.Apply(proposal, state, now, result);
                if (result.Applied) accepted++;
            }
            if (round >= 0)
            {
                us += Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
                bytes += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            if (accepted != 1 || Volatile.Read(ref visits) != 0 || state.Queue(key).QuarantinedCount(now) != count ||
                state.Queue(key).Transaction(proposals[0].Id).Single().Id != "ready")
                throw new InvalidOperationException("Unexpected filtered reservation or protected expiry scan.");
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            reservations = count, rounds, proposals = proposals.Length, accepted, refused = proposals.Length - accepted,
            expiryVisits = visits, microsecondsPerRound = us / rounds, allocatedBytesPerRound = bytes / rounds
        }));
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
            if (load.TryWait(waiters) is null) throw new InvalidOperationException("Missing waiter");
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
        MeasureBlockedQueues(state, function);
        return 0;
    }

    private static void MeasureBlockedQueues(AdmissionState state, DeploymentInformation template)
    {
        const int activeStreams = 2000;
        var active = ImmutableDictionary.CreateBuilder<string, ReadOnlyMemory<byte>>();
        for (int i = 0; i < activeStreams; i++)
            active.Add($"id-{i}", MemoryPackPayload.Serialize(new DurableStreamDelivery
            {
                Function = "other", ElementId = $"id-{i}", Replica = "other-pod"
            }));
        var payload = new SlimDataPayload
        {
            Hashsets = ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty
                .Add("\0stream:active-attempts", active.ToImmutable())
        };
        var policy = template.Admission! with { Async = new(true) };
        var functions = Enumerable.Range(0, 100).Select(i =>
            template with { Deployment = $"queue-{i}", Admission = policy }).ToArray();
        foreach (var function in functions)
            foreach (var pod in function.Pods)
                state.Publish(new(function.Deployment, pod.Uid!, 1, 1, state.Now, 300000, 10, false, true,
                    policy.Shared.Version, pod.MetricsTarget()));

        // Replay the former scan order on the exact same values as a control.
        foreach (bool preflight in new[] { false, true })
        {
            int decoded = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (var function in functions)
            {
                if (preflight && !HttpAdmission.HasEligibleTarget(state, function, 1)) continue;
                foreach (var bytes in active.Values)
                {
                    if (MemoryPackPayload.Deserialize<DurableStreamDelivery>(bytes.Span)!.Function == function.Deployment)
                        throw new InvalidOperationException("Unrelated stream fixture is invalid.");
                    decoded++;
                }
                if (HttpAdmission.HasEligibleTarget(state, function, 1)) throw new InvalidOperationException("Open queue");
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (decoded != (preflight ? 0 : functions.Length * activeStreams))
                throw new InvalidOperationException("Unexpected stream scan.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                blockedPods = template.Pods.Count, queues = functions.Length, activeStreams, preflight, decoded, allocated
            }));
        }
        if (DurableStreamStore.Running(payload, "other") != activeStreams ||
            DurableStreamStore.Running(payload, functions[0].Deployment) != 0)
            throw new InvalidOperationException("Stream occupancy mismatch");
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
                budget.Grants.Add(new("peer", pod.Incarnation, pod.Target, $"{pod.Incarnation}-{i}", CountFromTicks: 1));
        var first = new SlimDataPayload
        {
            KeyValues = ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty.Add(HttpAdmissionStore.Prefix + name,
                MemoryPackPayload.Serialize(budget))
        };
        budget.Grants[0] = budget.Grants[0] with { Owner = "replacement" };
        var second = first with { KeyValues = first.KeyValues.SetItem(HttpAdmissionStore.Prefix + name,
            MemoryPackPayload.Serialize(budget)) };
        void Pass(string mode, int i)
        {
            bool replaced = mode == "changed" && i % 2 == 0;
            var payload = replaced ? second : first;
            var view = mode == "decode" ? HttpAdmissionStore.Read(payload, name)! :
                AdmissionWorker.CurrentBudget(state, payload, name)!;
            if (view.Grants[0].Owner != (replaced ? "replacement" : "peer") ||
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
            budget.SetContract(id, "pending:" + proof);
            budget.SetTransport(new("", "uid", "pod", proof, CountFromTicks: start + TimeSpan.TicksPerSecond));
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
                    if (!item.IsFinished(now) || budget.Contract(item.Id) is not { } proof) continue;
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
                budget.Grants.Add(new("peer", pod.Incarnation, pod.Target, $"{pod.Incarnation}-{i}"));
        var image = new SlimDataPayload
        {
            KeyValues = ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty.Add(HttpAdmissionStore.Prefix + name,
                MemoryPackPayload.Serialize(budget)),
            Hashsets = ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty
        };
        // Change a slot without changing the policy revision. The alternating
        // single-reader control must decode on every transition.
        budget.Grants[0] = budget.Grants[0] with { Owner = "replacement" };
        var changed = image with { KeyValues = image.KeyValues.SetItem(HttpAdmissionStore.Prefix + name,
            MemoryPackPayload.Serialize(budget)) };
        void Select(string mode, int i)
        {
            bool alternate = mode == "changed" && i % 2 == 0;
            var payload = alternate ? changed : image;
            var view = mode is "shared" or "changed"
                ? load.ReadBudget(payload, name)!.Budget : HttpAdmissionStore.Read(payload, name)!;
            if (view.Grants[0].Owner != (alternate ? "replacement" : "peer"))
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
            else if (HttpAdmission.Candidates(payload, name, view, now, false, out _).Count != 0)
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
