using BenchmarkDotNet.Attributes;
using SlimData;

namespace SlimFaas.Benchmarks;

[MemoryDiagnoser]
[InvocationCount(4, 1)]
public class DeadlineBenchmarks
{
    [Params(1, 16, 64, 128, 256, 512, 1000, 4096)]
    public int Depth { get; set; }

    [Params("ascending", "equal", "unordered", "none", "mixed")]
    public string Shape { get; set; } = "";

    private AdaptiveBatchEnqueueOptions[] _options = [];

    [GlobalSetup]
    public void Setup()
    {
        _options = new AdaptiveBatchEnqueueOptions[Depth];
        for (int i = 0; i < Depth; i++)
        {
            int? milliseconds = Shape switch
            {
                "ascending" => i,
                "equal" => 1,
                "unordered" => i * 31 % 73,
                "mixed" when i % 2 == 0 => i * 31 % 73,
                _ => null
            };
            _options[i] = new(milliseconds is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        }
    }

    // Fixed timestamps make equal deadlines identical. Hold the first handler
    // until the requested backlog is present, then drain in production-size batches.
    private sealed class FixedClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    [Benchmark]
    public async Task FillAndDrain()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var batcher = new MultiRateAdaptiveBatcher(timeProvider: new FixedClock());
        batcher.RegisterKind<int, int>("jobs", async (items, token) =>
        {
            if (entered.TrySetResult()) await release.Task.WaitAsync(token);
            return items;
        }, maxBatchSize: 512, timingProvider: static () => default);
        var pending = new Task<int>[Depth + 1];
        pending[0] = batcher.EnqueueAsync<int, int>("jobs", -1);
        await entered.Task;
        for (int i = 0; i < Depth; i++)
            pending[i + 1] = batcher.EnqueueAsync<int, int>("jobs", i, _options[i]);
        release.SetResult();
        await Task.WhenAll(pending);
    }
}
