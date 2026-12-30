"""Instrument the synchronous path in a disposable archive, then summarize per-request spans."""
import argparse
import csv
from datetime import datetime
import json
from pathlib import Path
import statistics
import sys
from review import save

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "2026-12-29/slots"))
from probe import replace


def install(root, buffered=False):
    base = root / "src/SlimFaas"
    program = base / "Program.cs"
    anchor = "WebApplication app = builder.Build();"
    replace(program, anchor, anchor + '''
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/function", StringComparison.OrdinalIgnoreCase))
    {
        await next(context);
        return;
    }
    var span = new GatewaySpan();
    context.Items[typeof(GatewaySpan)] = span;
    await next(context);
    span.Complete(context.Response.StatusCode);
});''')
    send = base / "SendClient.cs"
    anchor = '''                responseMessage = await httpClient.SendAsync(targetRequestMessage,
                    HttpCompletionOption.ResponseHeadersRead, finalToken);'''
    replace(send, anchor, '''                var span = httpContext.Items[typeof(GatewaySpan)] as GatewaySpan;
                span?.Dispatch();
''' + anchor + '''
                span?.Headers();''')
    with (base / "GatewaySpan.cs").open("x") as stream:
        source = '''using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SlimFaas;

internal sealed class GatewaySpan
{
    private static readonly System.Threading.Lock Gate = new();
    private static readonly StreamWriter Output = Open();
    private static long _lastFlush;
    private readonly long _arrival = Stopwatch.GetTimestamp();
    private long _send;
    private long _headers;
    private int _attempts;

    private static StreamWriter Open()
    {
        string directory = Environment.GetEnvironmentVariable("SLIMFAAS_PROBES")
            ?? throw new InvalidOperationException("Set SLIMFAAS_PROBES");
        string path = Path.Combine(directory, $"gateway-{Environment.ProcessId}.csv");
        var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false), 16384);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (Gate) output.Flush(); };
        return output;
    }

    internal void Dispatch()
    {
        _attempts++;
        _send = Stopwatch.GetTimestamp();
    }

    internal void Headers() => _headers = Stopwatch.GetTimestamp();

    internal void Complete(int status)
    {
        long end = Stopwatch.GetTimestamp();
        long utc = DateTime.UtcNow.Ticks;
        long before = Stopwatch.GetElapsedTime(_arrival, _send).Ticks;
        long upstream = Stopwatch.GetElapsedTime(_send, _headers).Ticks;
        long after = Stopwatch.GetElapsedTime(_headers, end).Ticks;
        lock (Gate)
        {
            Output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{utc},{_attempts},{status},{before},{upstream},{after}"));
            if (end - _lastFlush > Stopwatch.Frequency)
            {
                _lastFlush = end;
                Output.Flush();
            }
        }
    }
}
'''
        if not buffered:
            source = source.replace("        return output;", '''        _timer = new Timer(_ =>
        {
            lock (Gate) output.Flush();
        }, null, 1000, 1000);
        return output;''').replace("    private static long _lastFlush;", '''    private static long _lastFlush;
    private static Timer? _timer;''')
        stream.write(source)


def utc_ticks(iso):
    return round(datetime.fromisoformat(iso).timestamp() * 10**7) + 621355968000000000


def summarize(run):
    report = json.loads((run / "workload/results.json").read_text())
    spans, fragments = [], 0
    for path in sorted((run / "probes").glob("gateway-*.csv")):
        with path.open() as stream:
            for line in stream:
                if not line.endswith("\n"):
                    fragments += 1
                    continue
                row = next(csv.reader([line]))
                if len(row) != 6:
                    raise ValueError(f"Truncated span in {path}")
                spans.append(tuple(map(int, row)))
    for case in report["LatencyRuns"]:
        if case["Mode"] != "sync":
            continue
        ev = case["Resources"]["Evidence"]
        start, end = [utc_ticks(ev[k + "AtUtc"]) for k in ("Started", "Finished")]
        times = [r[3:] for r in spans if start <= r[0] <= end and r[1] == 1 and 200 <= r[2] < 300 and min(r[3:]) >= 0]
        observed = sum(start <= r[0] <= end for r in spans)
        if case["Failed"] or not times or len(times) != observed or observed > case["Completed"]:
            raise ValueError(f"Span coverage {len(times)}/{observed}/{case['Completed']}")
        coverage = "complete" if observed == case["Completed"] else "incomplete"
        result = dict(run=run.name, c=case["Concurrency"], rep=case["Repetition"], count=observed,
                      expected=case["Completed"], file_fragments=fragments, coverage=coverage)
        if coverage != "complete":
            yield result
            continue
        for k, values in zip(("pre_send", "upstream_headers", "post_headers", "outside", "total"),
                             zip(*[(a, b, c, a+c, a+b+c) for a, b, c in times])):
            quantiles = statistics.quantiles(values, n=100, method="inclusive")
            for p in (50, 95, 99):
                result[f"{k}_p{p}_us"] = quantiles[p - 1] / 10
        yield result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--install", type=Path)
    parser.add_argument("--buffered", action="store_true")
    parser.add_argument("--output", type=Path)
    parser.add_argument("runs", type=Path, nargs="*")
    opt = parser.parse_args()
    if opt.install:
        install(opt.install, opt.buffered)
    elif opt.runs and opt.output:
        save(opt.output, [row for run in opt.runs for row in summarize(run)])
    else:
        parser.error("Choose --install ARCHIVE or --output CSV RUN ...")
