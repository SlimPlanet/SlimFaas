using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SlimData;
using SlimData.Commands;

namespace SlimFaasBenchmark;

// Single-replica deterministic replay. The platform workload measures the
// transport separately. Keep this driver compilable against pre-admission main.
internal static class QueueDrainProbe
{
    private const long Start = 639000000000000000;
    private const string Key = "Queue:probe";

    internal static int Run(CommandArguments args)
    {
        int count = args.GetInt("messages", 1000, 1, 100000);
        int width = args.GetInt("concurrency", 32, 1, 128);
        string mode = args.Get("mode", "Default");
        bool dlq = bool.Parse(args.Get("dlq", "false"));
        bool deferred = bool.Parse(args.Get("deferred", "false"));
        int timeout = args.GetInt("timeout", 60, 1, 3600);
        if (mode is not ("Default" or "Strict" or "StrictBatched"))
            throw new ArgumentException("Expected Default, Strict or StrictBatched.");
        if (mode == "Default" && deferred)
            throw new ArgumentException("Deferred replay requires Strict or StrictBatched. Default replay sends immediate callbacks.");
        bool grants = bool.Parse(args.Get("grants", "false"));
        if (grants && (mode == "Default" || dlq || deferred))
            throw new ArgumentException("Grant replay requires a strict mode with no queue options.");
        Replay(128, width, mode, dlq, deferred, timeout, false, grants);
        return Replay(count, width, mode, dlq, deferred, timeout, true, grants);
    }

    private static int Replay(int count, int width, string mode, bool dlq, bool deferred, int timeout, bool publish, bool grants)
    {
        var state = new SlimDataState(ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
            ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty, ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
        if (dlq)
            DeadLetterStateMachine.Apply(new()
            {
                Action = DeadLetterAction.Policy, Function = "probe", NowTicks = Start,
                Policy = new() { Enabled = true, MaxLength = 10000, MaxAgeSeconds = 600 }
            }, state);
        string[] ids = Enumerable.Range(0, count).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
        if (!grants) SlimDataInterpreter.DoListLeftPushBatchAsync(new()
        {
            Items = ids.Select((id, i) => new ListLeftPushBatchCommand.BatchItem
            {
                Key = Key, Identifier = id, Value = BitConverter.GetBytes(i), NowTicks = Start,
                RetryTimeout = 30, Retries = [1], HttpStatusCodesWorthRetrying = [500, 504]
            }).ToList()
        }, state).AsTask().GetAwaiter().GetResult();

        int sequence = 0, operations = 0;
        SlimDataBatchOperationResult[] Apply(SlimDataBatchOperation[] batch)
        {
            operations += batch.Length;
            var envelope = new SlimDataRaftBatchEnvelope { Requests = [new()
            {
                ProducerId = "probe", GenerationId = "run", Sequence = ++sequence, RequestId = $"batch-{sequence}",
                Operations = batch
            }] };
            var context = new SlimDataCommandBatchContext();
            var cmd = new ExecuteBatchCommand { Payload = SlimDataRaftBatchEnvelopeCodec.Serialize(envelope) };
            SlimDataInterpreter.DoExecuteBatchAsync(cmd, state, context).AsTask().GetAwaiter().GetResult();
            var results = context.Responses[0].Results;
            if (results.Length != batch.Length || results.Any(r => !r.Applied))
                throw new InvalidDataException("A committed operation did not succeed.");
            return results;
        }

#if !LEGACY_QUEUE
        SlimDataBatchOperation Command(HttpAdmissionMutation m) => new()
        {
            Key = Key, NowTicks = Start + sequence + 1, Kind = SlimDataBatchOperationKind.HttpAdmission,
            RequestId = $"command-{sequence}-{m.Id}", Value = MemoryPackPayload.Serialize(m)
        };
        if (mode != "Default")
            Apply([Command(new()
            {
                Function = "probe", Term = 1, Revision = 1, Maximum = width, Batched = mode == "StrictBatched",
                Pods = [new("pod", "uid", width, true, true)]
            })]);
#else
        if (mode != "Default") throw new ArgumentException("Admission unavailable in this source.");
#endif
        bool[] ledger = new bool[count];
        var times = new List<double>();
        int completed = 0;
        operations = 0;
        int offset = sequence;
        using var process = Process.GetCurrentProcess();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        int[] gc = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        var cpu = process.TotalProcessorTime;
        long allocated = GC.GetTotalAllocatedBytes(true);
#if QUEUE_PROBE
        QueueProbeCounters.Reset();
#endif
        long started = Stopwatch.GetTimestamp();
        while (completed < count && Stopwatch.GetElapsedTime(started).TotalSeconds < timeout)
        {
            long cycle = Stopwatch.GetTimestamp();
#if !LEGACY_QUEUE
            if (grants)
            {
                var claims = ids.Skip(completed).Take(width).Select(id => new HttpAdmissionMutation
                {
                    Function = "probe", Term = 1, Revision = 1, Incarnation = "uid", Owner = "gateway", Id = id,
                    Action = HttpAdmissionAction.Acquire
                }).ToArray();
                Apply(claims.Select(Command).ToArray());
                Apply(claims.Select(c => Command(c with { Action = HttpAdmissionAction.Release })).ToArray());
                completed += claims.Length;
                times.Add(Stopwatch.GetElapsedTime(cycle).TotalMilliseconds);
                continue;
            }
#endif
            string tx = $"pop-{completed}";
            SlimDataBatchOperation pop = new()
            {
                Kind = SlimDataBatchOperationKind.ListRightPop, Key = Key, RequestId = tx, NowTicks = Start + sequence + 1,
                Count = width, TransactionId = tx, ReservedIps = Enumerable.Repeat("pod", width).ToArray()
            };
#if !LEGACY_QUEUE
            if (mode != "Default")
                pop = Command(new()
                {
                    Action = HttpAdmissionAction.Dequeue, Function = "probe", Id = tx, Term = 1, Revision = 1,
                    Count = width, Incarnation = "uid"
                });
#endif
            var items = Apply([pop])[0].QueueItems!;
            if (items.Length != Math.Min(width, count - completed)) throw new InvalidDataException("Unexpected pop size.");
            foreach (var item in items)
            {
                int i = BitConverter.ToInt32(item.Data);
                if (i != completed || ledger[i] || item.Id != ids[i] || item.TryNumber != 0)
                    throw new InvalidDataException("Duplicate, reordered or mismatched delivery.");
                ledger[i] = true;
                completed++;
            }
#if !LEGACY_QUEUE
            if (mode != "Default")
            {
                void Settle(HttpAdmissionAction action, int code)
                {
                    Apply(items.Select(item => Command(new()
                    {
                        Function = "probe", Action = action, Id = item.Id, Status = code,
                        Source = action == HttpAdmissionAction.Callback ? "Callback" : "Http",
                        ProofHash = StreamPublication.HashText(StreamPublication.Token("probe", item.Id, 0, tx))
                    })).ToArray());
                }
                Settle(HttpAdmissionAction.Response, deferred ? 202 : 200);
                if (deferred) Settle(HttpAdmissionAction.Callback, 200);
            }
            else
#endif
            {
                Apply([new()
                {
                    Kind = SlimDataBatchOperationKind.ListCallback, Key = Key, RequestId = $"ack-{completed}",
                    NowTicks = Start + sequence + 1, CallbackItems = items.Select(item => new QueueItemStatus(item.Id, 200)).ToArray()
                }]);
            }
            times.Add(Stopwatch.GetElapsedTime(cycle).TotalMilliseconds);
        }
        double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        var cpuTime = process.TotalProcessorTime - cpu;
        bool drained = completed == count && (grants || ledger.All(x => x) && state.Queues[Key].IsEmpty);
#if !LEGACY_QUEUE
        if (grants) drained &= HttpAdmissionStore.Read(state.CapturePayload(), "probe")!.Slots.All(slot => slot.Id.Length == 0);
#endif
        times.Sort();
        double Quantile(double q) => times[(int)Math.Ceiling(q * times.Count) - 1];
        if (publish) Console.WriteLine(JsonSerializer.Serialize(new
        {
            mode, dlq, deferred, grants, count, width, completed, drained, elapsed, cpuMs = cpuTime.TotalMilliseconds,
            bytesPerMessage = allocated / Math.Max(1, completed), perSecond = completed / elapsed,
            peakRss = process.PeakWorkingSet64, batches = sequence - offset, operations,
            cycleP95 = Quantile(.95), cycleP99 = Quantile(.99),
#if QUEUE_PROBE
            elementReads = QueueProbeCounters.Reads, copies = QueueProbeCounters.Copies,
#endif
            collections = gc.Select((initial, gen) => GC.CollectionCount(gen) - initial).ToArray()
        }));
        return drained ? 0 : 2;
    }
}
