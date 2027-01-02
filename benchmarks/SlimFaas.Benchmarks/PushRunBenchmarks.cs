using System.Collections.Immutable;
using BenchmarkDotNet.Attributes;
using SlimData;
using SlimData.Commands;

namespace SlimFaas.Benchmarks;

[MemoryDiagnoser]
public class PushRunBenchmarks
{
    [Params(1, 16, 128, 512)]
    public int Count { get; set; }

    [Params(false, true)]
    public bool AlternateRetries { get; set; }

    private ExecuteBatchCommand _command;

    [GlobalSetup]
    public void Setup()
    {
        var request = new SlimDataCommandBatchRequest
        {
            ProducerId = "producer", RequestId = "batch", Sequence = 1, GenerationId = "generation",
            Operations = Enumerable.Range(0, Count).Select(i => new SlimDataBatchOperation
            {
                Kind = SlimDataBatchOperationKind.ListLeftPush, Key = "Queue:jobs",
                NowTicks = 1, ElementId = $"job-{i}", RequestId = $"push-{i}",
                Value = new byte[128], RetryTimeoutSeconds = 30,
                Retries = AlternateRetries && i % 2 == 0 ? [1] : [1, 2, 4], HttpStatusRetries = [500, 503, 504]
            }).ToArray()
        };
        _command = new() { Payload = SlimDataRaftBatchEnvelopeCodec.Serialize(new() { Requests = [request] }) };
    }

    [Benchmark]
    public async ValueTask<int> ApplyEntry()
    {
        var state = new SlimDataState(
            ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty,
            ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty,
            ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty);
        await SlimDataInterpreter.DoExecuteBatchAsync(_command, state);
        return state.Queue("Queue:jobs").Count;
    }
}
