"""Add an isolated fixed-offer intake diagnostic to BenchmarkRunner and BenchmarkTarget."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "2026-12-29/slots"))
from probe import replace


def install(root):
    if (root / ".git").exists():
        raise ValueError("Use a disposable source archive")
    app = root / "benchmarks/SlimFaas.Benchmarks/Application"
    runner, target = app / "BenchmarkRunner.cs", app / "BenchmarkTarget.cs"
    anchor = "        var latencyRuns = new List<LatencyRunResult>();"
    replace(runner, anchor, '''        if (Environment.GetEnvironmentVariable("INTAKE_PLAN") is { Length: > 0 } intake)
            return await IntakeAsync(options, client, intake);

''' + anchor)
    anchor = "    private static byte[] CreatePayload(int length)"
    replace(runner, anchor, (Path(__file__).with_name("runner.cs.txt")).read_text() + "\n" + anchor)
    anchor = '        app.MapGet("/health", () => Results.Text("OK"));'
    replace(target, anchor, anchor + '''
        var study = new ConcurrentDictionary<string, ConcurrentQueue<string>>(StringComparer.Ordinal);
        app.MapGet("/benchmark/intake/{key}", (string key) =>
            Results.Text(study.TryGetValue(key, out var rows) ? string.Join("\\n", rows) : ""));''')
    anchor = "                await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);"
    replace(target, anchor, (Path(__file__).with_name("target.cs.txt")).read_text() + "\n" + anchor)


if __name__ == "__main__":
    install(Path(sys.argv[1]))
