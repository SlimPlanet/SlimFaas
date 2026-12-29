"""Meter only steady async traffic in an archived benchmark driver."""
import sys
from pathlib import Path

from probe import replace


def install(root):
    if (root / ".git").exists():
        raise ValueError("Use a disposable source archive")
    path = root / "benchmarks/SlimFaas.Benchmarks/Application/BenchmarkRunner.cs"
    anchor = "        long deadline = started + (long)(duration.TotalSeconds * Stopwatch.Frequency);"
    replace(path, anchor, anchor + '''
        int rate = mode == "async"
            ? int.Parse(Environment.GetEnvironmentVariable("SLIMFAAS_SLOT_RATE") ?? "0", CultureInfo.InvariantCulture)
            : 0;
        int target = checked((int)(rate * duration.TotalSeconds));
        int next = -1;''')
    anchor = """                while (Stopwatch.GetTimestamp() < deadline)
                {
                    long requestStarted = Stopwatch.GetTimestamp();"""
    replace(path, anchor, '''                while (rate > 0 || Stopwatch.GetTimestamp() < deadline)
                {
                    int ordinal = -1;
                    if (rate > 0)
                    {
                        ordinal = Interlocked.Increment(ref next);
                        if (ordinal >= target) break;
                        long due = started + ordinal * Stopwatch.Frequency / rate;
                        long now = Stopwatch.GetTimestamp();
                        if (now < due)
                            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(
                                (due - now) * 1000d / Stopwatch.Frequency))).ConfigureAwait(false);
                    }
                    long requestStarted = Stopwatch.GetTimestamp();''')
    anchor = "                            string requestId = Guid.NewGuid().ToString(\"N\");"
    replace(path, anchor, anchor + '''
                            if (rate > 0)
                                requestId = string.Create(CultureInfo.InvariantCulture, $"{ordinal:D8}{requestId[8..]}");''')
    anchor = """        await Task.WhenAll(workers);
        return Stopwatch.GetElapsedTime(started);"""
    replace(path, anchor, '''        await Task.WhenAll(workers);
        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        if (rate > 0 && runId is not null)
            Console.WriteLine(FormattableString.Invariant(
                $"SlotSchedule {rate} {target} {started} {Stopwatch.Frequency}"));
        return elapsed;''')


if __name__ == "__main__":
    install(Path(sys.argv[1]))
