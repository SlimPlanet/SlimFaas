"""Add a fixed-rate diagnostic mode to an archived driver. Keep official binaries separate."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "2026-12-29/slots"))
from driver import install as slots, replace


def install(root):
    slots(root)
    app = root / "benchmarks/SlimFaas.Benchmarks/Application"
    runner = app / "BenchmarkRunner.cs"
    target = app / "BenchmarkTarget.cs"
    # Same host in these experiments. UTC is used for interprocess joins.
    replace(target, "                            requestId,\n                            TimeSpan.FromTicks", """                            requestId,
                            receivedTicks,
                            TimeSpan.FromTicks""")
    replace(target, "    public void Record(string requestId, double arrivalMilliseconds", """    private readonly Dictionary<long, int> _bins = [];
    public void Record(string requestId, long received, double arrivalMilliseconds""")
    replace(target, "            _arrivalMilliseconds.Add(arrivalMilliseconds);", """            long slot = received / TimeSpan.TicksPerMillisecond / 100;
            _bins[slot] = _bins.GetValueOrDefault(slot) + 1;
            _arrivalMilliseconds.Add(arrivalMilliseconds);""")
    replace(target, "completions.Average());", "completions.Average(), new Dictionary<long, int>(_bins));")
    replace(target, "double CompletionMeanMilliseconds = 0)", """double CompletionMeanMilliseconds = 0,
    Dictionary<long, int>? Received = null)""")

    anchor = "        var latencyRuns = new List<LatencyRunResult>();"
    replace(runner, anchor, """        if (Environment.GetEnvironmentVariable("SLIMFAAS_SWEEP") is { Length: > 0 } plan)
            return await SweepAsync(client, options, plan);

""" + anchor)
    anchor = "    private static async Task<LatencyCaseData> RunLatencyCaseAsync("
    replace(runner, anchor, r'''    private static int _rate;
    private static long[] _issued = [];
    private static long[] _accepted = [];
    private static long[] _delay = [];

    private static async Task<int> SweepAsync(HttpClient client, RunnerOptions options, string plan)
    {
        byte[] payload = CreatePayload(4096);
        int sequence = 0;
        bool passed = true;
        foreach (string step in plan.Split(','))
        {
            string path = Path.Combine(options.OutputDirectory,
                string.Create(CultureInfo.InvariantCulture, $"part-{++sequence:D2}"));
            Console.WriteLine(FormattableString.Invariant($"Stage,{sequence},{step},{DateTime.UtcNow.Ticks}"));
            string[] fields = step.Split('x');
            int amount = int.Parse(fields[1], CultureInfo.InvariantCulture);
            if (fields[0] == "idle")
                await Task.Delay(TimeSpan.FromSeconds(amount));
            else if (fields[0] is "paced" or "burst")
            {
                bool single = fields[0] == "paced";
                var run = await RunFixedAsyncWorkloadAsync(client, options, fields[0], payload,
                    single ? 1 : 64, amount, single ? 100 : 0, sequence);
                await File.WriteAllTextAsync(path + ".json", JsonSerializer.Serialize(run, JsonOptions));
                passed &= run.Failed == 0 && run.Missing == 0 && run.Duplicates == 0 && run.Accepted == amount;
            }
            else
            {
                _rate = int.Parse(fields[0], CultureInfo.InvariantCulture);
                int count = checked(_rate * amount);
                _issued = new long[count];
                _accepted = new long[count];
                _delay = new long[count];
                var data = await RunLatencyCaseAsync(client,
                    options with { WarmupSeconds = 0, DurationSeconds = amount }, "async",
                    payload, options.Concurrency.Single(), sequence);
                var run = data.Result;
                await File.WriteAllTextAsync(path + ".json", JsonSerializer.Serialize(run, JsonOptions));
                using (var file = new BinaryWriter(new FileStream(path + ".ticks", FileMode.CreateNew)))
                    for (int i = 0; i < count; i++)
                    {
                        file.Write(_issued[i]);
                        file.Write(_accepted[i]);
                        file.Write(_delay[i]);
                    }
                await using var stream = CreateSamplesStream(path + ".csv.gz", "csv.gz");
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                await AppendSamplesCsvAsync(writer, data.Samples);
                passed &= run.Completed == count && run.Failed == 0 && run.AsyncMissing == 0 && run.AsyncDuplicates == 0;
            }
            Console.WriteLine(FormattableString.Invariant($"End,{sequence},{step},{DateTime.UtcNow.Ticks}"));
        }
        return passed ? 0 : 1;
    }

''' + anchor)
    replace(runner, '''int.Parse(Environment.GetEnvironmentVariable("SLIMFAAS_SLOT_RATE") ?? "0", CultureInfo.InvariantCulture)''', "_rate")
    anchor = "                    long requestStarted = Stopwatch.GetTimestamp();"
    replace(runner, anchor, anchor + '''
                    if (rate > 0 && runId is not null)
                    {
                        _issued[ordinal] = DateTime.UtcNow.Ticks;
                        _delay[ordinal] = requestStarted - started - ordinal * Stopwatch.Frequency / rate;
                    }''')
    anchor = "                        samples?.Enqueue(new RequestSample(\n                            mode,\n                            payload.Length,\n                            concurrency,\n                            repetition,\n                            true,"
    replace(runner, anchor, """                        if (rate > 0 && runId is not null)
                            _accepted[ordinal] = DateTime.UtcNow.Ticks;
""" + anchor)

    journal = root / "benchmarks/Common/RequestJournal.cs"
    replace(journal, "        _writer = new StreamWriter(new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),\n"
            "            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };", """        Path += ".gz";
        _writer = new StreamWriter(new System.IO.Compression.GZipStream(
            new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            System.IO.Compression.CompressionLevel.Fastest), new UTF8Encoding(false), 65536);""")


if __name__ == "__main__":
    install(Path(sys.argv[1]))
