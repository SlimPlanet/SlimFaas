"""Add two application-idle controls to the archived fixed-rate driver."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "slots"))
from driver import install
from probe import replace


def prepare(root):
    install(root)
    path = root / "benchmarks/SlimFaas.Benchmarks/Application/BenchmarkRunner.cs"
    anchor = "    private static async Task<IReadOnlyList<AsyncWorkloadResult>> RunFocusedAsyncWorkloadsAsync("
    replace(path, anchor, '''    private static async Task MeasureIdleAsync(HttpClient client, RunnerOptions options, string label)
    {
        await WaitForQueueToDrainAsync(client, options.NodeUrls, options.Function, options.AsyncDrainTimeout);
        await using var monitor = await ClusterResourceMonitor.StartAsync(client, options.NodeUrls);
        await using var mirror = await ClusterResourceMonitor.StartAsync(client, options.NodeUrls, diagnostics: false);
        await Task.Delay(TimeSpan.FromSeconds(25)).ConfigureAwait(false);
        _ = await mirror.CompleteAsync(0);
        // One observation per interval. Only raw CPU, RSS and counter deltas are used.
        AsyncResourceUsage idle = await monitor.CompleteAsync(1)
            ?? throw new InvalidOperationException("Missing idle metrics.");
        var first = idle.InitialSnapshot!.Nodes;
        var last = idle.FinalProcessSnapshot!.Nodes;
        var refreshed = idle.FinalDiagnosticsSnapshot!.Nodes;
        for (int i = 0; i < first.Count; i++)
        {
            var a = first[i];
            var b = last[i];
            var c = refreshed[i];
            Console.WriteLine(FormattableString.Invariant(
                $"IdleWindow,{label},{a.Node},{a.ProcessStartTimeSeconds:R},{a.CapturedAtUtc:O},{b.CapturedAtUtc:O},{a.CpuSeconds:R},{b.CpuSeconds:R},{a.RaftEntries},{c.RaftEntries},{a.DiagnosticsCpuSeconds:R},{c.DiagnosticsCpuSeconds:R},{idle.PeakWorkingSetBytes}"));
        }
    }

''' + anchor)
    for position, label in (("paced", "before"), ("burst", "after")):
        anchor = '            Console.WriteLine(\n                $"Async ' + position + ' messages='
        replace(path, anchor,
                f'            await MeasureIdleAsync(client, options, "{label}");\n' + anchor)


if __name__ == "__main__":
    prepare(Path(sys.argv[1]))
