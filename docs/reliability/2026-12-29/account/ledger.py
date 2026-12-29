"""Instrument a disposable source archive, without changing production counters."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "slots"))
from probe import replace

PROBE = r'''using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SlimData;

internal static class WalStudy
{
    private static readonly System.Threading.Lock Gate = new();
    private static readonly StreamWriter Output = Open();
    private static long _lastFlush;
    [ThreadStatic] private static int[]? _actions;

    private static StreamWriter Open()
    {
        string dir = Environment.GetEnvironmentVariable("SLIMFAAS_PROBES")
            ?? throw new InvalidOperationException("Set SLIMFAAS_PROBES");
        string path = Path.Combine(dir, $"node-{Environment.ProcessId}-{Stopwatch.GetTimestamp()}.csv");
        var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 16384);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (Gate) output.Flush(); };
        return output;
    }

    internal static long Start() => Stopwatch.GetTimestamp();

    internal static void Record(string kind, long start, long index = 0, long bytes = 0, string detail = "")
    {
        long end = Stopwatch.GetTimestamp();
        long utc = DateTime.UtcNow.Ticks;
        lock (Gate)
        {
            Output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{kind},{utc},{Stopwatch.GetElapsedTime(start, end).Ticks},{index},{bytes},{detail}"));
            if (end - _lastFlush > Stopwatch.Frequency)
            {
                _lastFlush = end;
                Output.Flush();
            }
        }
    }

    // The interpreter handles one envelope synchronously, including ApplyRun.
    internal static void Begin() => Array.Clear(_actions ??= new int[16]);
    internal static void Observe(HttpAdmissionAction action) => _actions![(int)action]++;

    internal static string Describe(SlimDataRaftBatchEnvelope envelope, SlimDataCommandBatchResponse[] responses)
    {
        Span<int> kinds = stackalloc int[16];
        kinds.Clear();
        int duplicates = 0, gaps = 0, items = 0, rejected = 0;
        foreach (var request in envelope.Requests)
            foreach (var op in request.Operations)
                kinds[(int)op.Kind]++;
        foreach (var response in responses)
        {
            if (response.Duplicate) duplicates++;
            if (response.SequenceGap) gaps++;
            foreach (var result in response.Results)
            {
                items += result.QueueItems?.Length ?? 0;
                if (!result.Applied) rejected++;
            }
        }
        var counts = new StringBuilder(80);
        for (int i = 0; i < kinds.Length; i++)
        {
            if (kinds[i] != 0) counts.Append(CultureInfo.InvariantCulture, $"k{i}:{kinds[i]}|");
            if (_actions![i] != 0) counts.Append(CultureInfo.InvariantCulture, $"a{i}:{_actions[i]}|");
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"{envelope.Requests.Length},{duplicates},{gaps},{items},{rejected},{counts}");
    }
}
'''


def install(root):
    if (root / ".git").exists():
        raise ValueError("Use a disposable source archive")
    base = root / "src/SlimData"
    with (base / "WalStudy.cs").open("x") as stream:
        stream.write(PROBE)
    interpreter = base / "SlimDataInterpreter.cs"
    anchor = "    internal long ApplyingTerm { get; set; }"
    replace(interpreter, anchor, anchor + '\n    internal string StudyRow { get; set; } = string.Empty;')
    anchor = "        var responses = new SlimDataCommandBatchResponse[envelope.Requests.Length];"
    replace(interpreter, anchor, "        WalStudy.Begin();\n" + anchor)
    anchor = "        if (context is SlimDataCommandBatchContext batchContext)"
    replace(interpreter, anchor, "        state.StudyRow = WalStudy.Describe(envelope, responses);\n" + anchor)
    anchor = "            ApplyCore(mutation, staged, budget, op.NowTicks, result);"
    replace(base / "HttpAdmission.cs", anchor, "            WalStudy.Observe(mutation.Action);\n" + anchor)

    state = base / "SlimPersistentState.cs"
    anchor = "            _state.ApplyingTerm = entry.Term;"
    replace(state, anchor, anchor + """
            _state.StudyRow = string.Empty;
            long applying = WalStudy.Start();""")
    anchor = "            await Interpreter.InterpretAsync(applicationEntry, entry.Context, token).ConfigureAwait(false);"
    replace(state, anchor, anchor + '''
            WalStudy.Record("apply", applying, entry.Index, entry.Length.GetValueOrDefault(),
                FormattableString.Invariant($"{entry.Term},{entry.CommandId},{(entry.Context is SlimDataCommandBatchContext ? 1 : 0)},{_state.StudyRow}"));''')

    snapshots = base / "SlimPersistentState.Snapshots.cs"
    anchor = "        await EndSnapshottingAsync(commit: true).ConfigureAwait(false);"
    replace(snapshots, anchor, '''        long waiting = _snapshottingProcess is null ? 0 : WalStudy.Start();
''' + anchor + '''
        if (waiting != 0) WalStudy.Record("barrier", waiting, entry.Index);''')
    anchor = "            await PersistAsync(writer.Writer, token).ConfigureAwait(false);"
    replace(snapshots, anchor, '''            long writing = WalStudy.Start();
''' + anchor + '''
            WalStudy.Record("snapshot", writing, index);
            long syncing = WalStudy.Start();''')
    anchor = "            return writer;"
    replace(snapshots, anchor, '            WalStudy.Record("sync", syncing, index, writer.Length);\n' + anchor)

    wal = base / "DurableWriteAheadLog.cs"
    for label, call in (("append", "long index = await base.AppendAsync(entry, token)"),
                        ("at", "await base.AppendAsync(entry, startIndex, token)"),
                        ("range", "await base.AppendAsync(entries, startIndex, skipCommitted, token)")):
        anchor = "        " + call + ".ConfigureAwait(false);"
        index = "index" if label == "append" else "startIndex"
        replace(wal, anchor, '        long appending = WalStudy.Start();\n' + anchor +
                f'\n        WalStudy.Record("{label}", appending, {index});')
    anchor = "            await _flush(token).ConfigureAwait(false);"
    replace(wal, anchor, "            long observing = WalStudy.Start();\n" + anchor +
            '\n            WalStudy.Record("flush", observing);')
    anchor = "            return await base.CommitAsync(endIndex, token).ConfigureAwait(false);"
    replace(wal, anchor, '''            long committing = WalStudy.Start();
            long result = await base.CommitAsync(endIndex, token).ConfigureAwait(false);
            WalStudy.Record("commit", committing, endIndex);
            return result;''')


if __name__ == "__main__":
    install(Path(sys.argv[1]))
