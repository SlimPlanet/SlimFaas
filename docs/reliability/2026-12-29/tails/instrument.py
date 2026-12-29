"""Instrument an unpacked git archive of C or D for local diagnostics only."""
import sys
from pathlib import Path

PROBE = r'''using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SlimData;

public static class TailProbe
{
    private static readonly System.Threading.Lock Gate = new();
    private static readonly StreamWriter Output = Open();

    private static StreamWriter Open()
    {
        var dir = Environment.GetEnvironmentVariable("SLIMFAAS_PROBES")
            ?? throw new InvalidOperationException("Set SLIMFAAS_PROBES to a fresh directory.");
        var file = Path.Combine(dir, $"node-{Environment.ProcessId}-{Stopwatch.GetTimestamp()}.csv");
        var output = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 65536);
        output.WriteLine(FormattableString.Invariant($"clock,{Stopwatch.Frequency}"));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (Gate) output.Flush(); };
        return output;
    }

    public static void Mark(string stage, string key, long time = 0, string extra = "")
    {
        if (time == 0) time = Stopwatch.GetTimestamp();
        long pause = GC.GetTotalPauseDuration().Ticks;
        lock (Gate)
        {
            Output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{stage},{key},{time},{pause},{extra}"));
        }
    }

    public static void Batch(SlimDataCommandBatchRequest batch, long start)
    {
        int pushes = 0, pops = 0, callbacks = 0;
        foreach (var operation in batch.Operations)
        {
            switch (operation.Kind)
            {
                case SlimDataBatchOperationKind.ListLeftPush:
                    pushes++;
                    Mark("member", operation.ElementId, start, batch.RequestId);
                    break;
                case SlimDataBatchOperationKind.ListRightPop: pops++; break;
                case SlimDataBatchOperationKind.ListCallback: callbacks++; break;
            }
        }
        Mark("batch", batch.RequestId, start, FormattableString.Invariant(
            $"{batch.GenerationId},{batch.ProducerId},{batch.Sequence},{batch.Operations.Length},{pushes},{pops},{callbacks}"));
    }

    internal static void Applied(SlimDataCommandBatchContext context, long start, long index, long term)
    {
        long end = Stopwatch.GetTimestamp();
        foreach (var response in context.Responses)
        {
            Mark("applied", response.RequestId, end, FormattableString.Invariant(
                $"{context.Replicating},{start},{index},{term},{response.Duplicate},{response.SequenceGap}"));
            foreach (var result in response.Results)
                if (result.Kind == SlimDataBatchOperationKind.ListRightPop && result.QueueItems is { } items)
                    foreach (var item in items)
                        Mark("reserved", item.Id, end, response.RequestId);
        }
    }
}
'''


def overlay(root):
    if (root / ".git").exists() or not (root / "src/SlimData").is_dir():
        raise ValueError("Expected a disposable git archive")
    edits = {}

    def add(name, anchor, code, after=False):
        path = root / "src" / (name + ".cs")
        source = edits.get(path, path.read_text())
        if source.count(anchor) != 1:
            raise ValueError(f"{name}: ambiguous or absent anchor {anchor!r}")
        edits[path] = source.replace(anchor, anchor + "\n" + code if after else code + "\n" + anchor)

    http = "SlimFaas/Endpoints/AsyncFunctionEndpoints"
    add(http, "        string queueElementId = Guid.NewGuid().ToString();",
        '        global::SlimData.TailProbe.Mark("ingress", queueElementId);', after=True)
    add(http, "        context.Response.Headers.Append(SlimQueuesWorker.SlimfaasElementId, id);",
        '        global::SlimData.TailProbe.Mark("accepted", id);')
    add("SlimFaas/SendClient", '                logger.LogAsyncTransportStage("enter-transport"',
        '                global::SlimData.TailProbe.Mark("transport", elementId);')

    producer = "SlimFaas/Database/SlimDataService"
    add(producer, "            return await partition.Batcher", '''            if (operation.Kind == SlimDataBatchOperationKind.ListLeftPush)
                TailProbe.Mark("queued", operation.ElementId);''')
    add(producer, "        var sequence = partition.LastSuccessfulSequence + 1;",
        "        long probeStart = Stopwatch.GetTimestamp();")
    add(producer, "        var payload = MemoryPackExactSerializer.Serialize(request);",
        "        TailProbe.Batch(request, probeStart);")
    add(producer, "                var response = await SendCommandBatchAsync(payload, cancellationToken)",
        '                TailProbe.Mark("send", request.RequestId);')
    add(producer, "                partition.LastSuccessfulSequence = sequence;",
        '                TailProbe.Mark("validated", request.RequestId);')

    leader = "SlimData/SlimDataCommandBatchCoordinator"
    add(leader, "                await Task.Delay(CoalesceWindow, _shutdown.Token)",
        "                long probeWindow = Stopwatch.GetTimestamp();")
    add(leader, "                RemoveFromQueueStatistics(batch, payloadBytes);",
        '''                long probeReady = Stopwatch.GetTimestamp();
                foreach (var producer in batch)
                    TailProbe.Mark("ready", producer.Request.RequestId, probeReady,
                        FormattableString.Invariant($"{producer.EnqueuedTimestamp},{probeWindow},{batch.Count},{payloadBytes}"));''')
    add("SlimData/CommandApplyContext", "public sealed class SlimDataCommandBatchContext : ISlimDataApplyContext\n{",
        "    internal long Replicating { get; set; }", after=True)
    add("SlimData/Endpoints", "            await cluster.ReplicateAsync(cmd, operationToken)",
        '''            if (cmd.Context is SlimDataCommandBatchContext probe)
                probe.Replicating = System.Diagnostics.Stopwatch.GetTimestamp();''')
    add("SlimData/Endpoints", "        return context.Responses;",
        '''        long probeReturned = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var producer in envelope.Requests)
            TailProbe.Mark("returned", producer.RequestId, probeReturned);''')
    state = "SlimData/SlimPersistentState"
    add(state, "        try\n        {\n            _state.ApplyingTerm = entry.Term;",
        "        long probeApply = Stopwatch.GetTimestamp();")
    add(state, "        if (_logger?.IsEnabled(LogLevel.Trace) == true && entry.Context is SlimDataCommandBatchContext",
        '''        if (entry.Context is SlimDataCommandBatchContext probe)
            TailProbe.Applied(probe, probeApply, entry.Index, entry.Term);
''')
    for flag, stage in [(1, "snapshot"), (0, "persisted")]:
        add(state, f"Volatile.Write(ref _isSnapshotting, {flag});",
            f'            TailProbe.Mark("{stage}", "-");', after=True)

    with (root / "src/SlimData/TailProbe.cs").open("x") as stream:
        stream.write(PROBE)
    for path, content in edits.items():
        path.write_text(content)


if __name__ == "__main__":
    overlay(Path(sys.argv[1]))
