using DotNext.IO;
using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Net.Cluster.Consensus.Raft.StateMachine;
using DotNext.Net.Cluster.Consensus.Raft.Commands;
using SlimData.Commands;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace SlimData.Tests;

public sealed class SnapshotPublicationTests
{
    private static IConfiguration Mode(string root, int mode) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SlimPersistentState.LogLocation] = root,
            [SlimPersistentState.IncrementalSnapshots] = (mode == 2).ToString(),
            [SlimPersistentState.SnapshotIntervalEntries] = "2",
            ["SlimFaas:Orchestrator"] = "Process",
            ["SLIMFAAS_BENCHMARK_SNAPSHOT"] = ((char)('A' + mode)).ToString(),
            ["SLIMFAAS_BENCHMARK_FULL_OVERLAP"] = mode == 1 ? "1" : "0"
        }).Build();

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(1, 2)]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    [InlineData(0, 3)]
    [InlineData(1, 3)]
    [InlineData(2, 3)]
    [InlineData(3, 0)]
    [InlineData(3, 1)]
    [InlineData(3, 2)]
    [InlineData(0, 4)]
    [InlineData(1, 4)]
    [InlineData(2, 4)]
    [InlineData(3, 4)]
    [InlineData(4, 0)]
    [InlineData(4, 1)]
    [InlineData(4, 2)]
    [InlineData(4, 3)]
    public async Task Only_overlapping_modes_apply_during_flush_and_all_modes_replay_the_same_WAL(int mode, int reader)
    {
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var options = new WriteAheadLog.Options { Location = Path.Combine(root, "wal") };
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int started = 0;
        try
        {
            await using (SlimPersistentState state = new(Mode(root, mode))
            {
                BeforeSnapshotFlush = (blocks, token) =>
                {
                    Interlocked.Increment(ref started);
                    entered.TrySetResult(blocks);
                    return resume.Task.WaitAsync(token);
                }
            })
            {
                await state.RestoreAsync();
                await using WriteAheadLog wal = new(options, state);
                await wal.InitializeAsync();
                await SetAsync(wal, "body", new byte[131072]);
                await SetAsync(wal, "value", [2]);
                Task third = SetAsync(wal, "value", [3]);
                Task? fourth = null;
                try
                {
                    Assert.Equal(mode is 2 or 3, await entered.Task.WaitAsync(deadline.Token));
                    Assert.Equal(mode, state.SnapshotPath.Mode);
                    if (mode != 0)
                    {
                        await third;
                        Assert.Equal(1, state.SnapshotPath.Overlap);
                        fourth = SetAsync(wal, "value", [4]);
                    }
                    // Observe the actual join, without inferring a block from elapsed time.
                    while (state.SnapshotPath.Waits == 0) await Task.Delay(1, deadline.Token);
                    Assert.False((fourth ?? third).IsCompleted);
                    Assert.Equal(1, Volatile.Read(ref started));
                    Assert.Null(((ISnapshotManager)state).Snapshot);
                    Assert.False(File.Exists(Path.Combine(root, "db", "2-1")));
                    Assert.Equal(0, state.SnapshotTotals.Flush);
                    if (mode == 0) Assert.Equal(2, state.SlimDataState.KeyValues["value"].Span[0]);
                }
                finally { resume.TrySetResult(); }
                await third;
                await (fourth ?? SetAsync(wal, "value", [4]));
                ISnapshot snapshot = ((ISnapshotManager)state).Snapshot!;
                Assert.Equal(2, snapshot.Index);
                Assert.Equal(1, snapshot.Term);
                Assert.Equal(1, state.SnapshotTotals.Count);
                Assert.True(state.SnapshotTotals.Flush > 0);
                if (mode < 2)
                {
                    Assert.Equal(0, state.SnapshotPath.Blocks);
                    Assert.Equal(0, state.SnapshotPath.Attempts);
                    Assert.Equal(0, state.SnapshotPath.Compared);
                }
            }
            await using SlimPersistentState restored = new(Mode(root, reader));
            await restored.RestoreAsync();
            Assert.Equal(2, restored.SlimDataState.KeyValues["value"].Span[0]);
            await using WriteAheadLog replay = new(options, restored);
            await replay.InitializeAsync();
            await replay.WaitForApplyAsync(4, deadline.Token);
            Assert.Equal(4, restored.SlimDataState.KeyValues["value"].Span[0]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Interrupted_local_writer_leaves_only_replayable_WAL(int mode)
    {
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var options = new WriteAheadLog.Options { Location = Path.Combine(root, "wal") };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using (SlimPersistentState state = new(Mode(root, mode))
            {
                BeforeSnapshotFlush = (_, token) =>
                {
                    entered.TrySetResult();
                    return Task.Delay(Timeout.Infinite, token);
                }
            })
            {
                await state.RestoreAsync();
                await using WriteAheadLog wal = new(options, state);
                await wal.InitializeAsync();
                await SetAsync(wal, "value", [1]);
                await SetAsync(wal, "value", [2]);
                await entered.Task.WaitAsync(deadline.Token);
                Assert.Null(((ISnapshotManager)state).Snapshot);
            }
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "db")));
            await using SlimPersistentState restored = new(root);
            await restored.RestoreAsync();
            await using WriteAheadLog replay = new(options, restored);
            await replay.InitializeAsync();
            await replay.WaitForApplyAsync(2, deadline.Token);
            Assert.Equal(2, restored.SlimDataState.KeyValues["value"].Span[0]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Overlapped_snapshot_is_frozen_at_its_own_index_and_replay_applies_the_next_value()
    {
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SlimPersistentState.LogLocation] = root,
            [SlimPersistentState.IncrementalSnapshots] = "true",
            [SlimPersistentState.SnapshotIntervalEntries] = "2"
        }).Build();
        try
        {
            var options = new WriteAheadLog.Options { Location = Path.Combine(root, "wal") };
            await using (SlimPersistentState state = new(config))
            {
                await state.RestoreAsync();
                await using WriteAheadLog wal = new(options, state);
                await wal.InitializeAsync();
                await SetAsync(wal, "body", new byte[131072]);
                await SetAsync(wal, "value", [2]);
                await SetAsync(wal, "value", [3]);
                await SetAsync(wal, "value", [4]);
                ISnapshot snapshot = ((ISnapshotManager)state).Snapshot!;
                Assert.Equal(2, snapshot.Index);
                Assert.Equal(1, snapshot.Term);
                Assert.Equal(1, state.SnapshotTotals.Count);
            }
            await using SlimPersistentState restored = new(root);
            await restored.RestoreAsync();
            Assert.Equal(2, restored.SlimDataState.KeyValues["value"].Span[0]);
            await using WriteAheadLog replay = new(options, restored);
            await replay.InitializeAsync();
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
            await replay.WaitForApplyAsync(4, deadline.Token);
            Assert.Equal(4, restored.SlimDataState.KeyValues["value"].Span[0]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Startup_retains_a_truncated_newer_snapshot_and_restores_the_previous_complete_one()
    {
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        System.IO.Compression.ZipFile.ExtractToDirectory(
            Path.Combine(AppContext.BaseDirectory, "Snapshots", "dotnext-6.6.0-wal.zip"), root);
        string incomplete = Path.Combine(root, "db", "1000-1");
        await File.WriteAllBytesAsync(incomplete, new byte[4]);
        try
        {
            await using SlimPersistentState state = new(root);
            await state.RestoreAsync();
            Assert.Equal(151, ((ISnapshotManager)state).Snapshot!.Index);
            Assert.Equal("value-for-existing-0", Encoding.UTF8.GetString(state.SlimDataState.KeyValues["data:set:existing-0"].Span));
            Assert.Equal(new byte[4], await File.ReadAllBytesAsync(incomplete));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Invalid_incoming_snapshot_preserves_previously_applied_values()
    {
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            await using SlimPersistentState state = new(root);
            await state.RestoreAsync();
            await using WriteAheadLog wal = new(new WriteAheadLog.Options { Location = Path.Combine(root, "wal") }, state);
            await wal.InitializeAsync();
            await SetAsync(wal, "confirmed", "retained"u8.ToArray());
            Exception? failure = await Record.ExceptionAsync(async () =>
                await wal.AppendAsync(new SnapshotBytes(new byte[4], 4), 10, CancellationToken.None));
            Assert.NotNull(failure);
            Assert.Equal("retained"u8.ToArray(), state.SlimDataState.KeyValues["confirmed"].ToArray());
            Assert.False(File.Exists(Path.Combine(root, "db", "10-1")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Snapshot_transfer_keeps_the_exact_persisted_bytes_across_buffer_boundaries(int mode)
    {
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            await using SlimPersistentState state = new(Mode(root, mode));
            await state.RestoreAsync();
            await using WriteAheadLog wal = new(new WriteAheadLog.Options { Location = Path.Combine(root, "wal") }, state);
            await wal.InitializeAsync();
            byte[] body = Enumerable.Range(0, 131079).Select(static value => (byte)value).ToArray();
            await SetAsync(wal, "body", body);
            await SetAsync(wal, "boundary", [1]);
            await SetAsync(wal, "live", [2]);
            await SetAsync(wal, "live", [3]);
            ISnapshot snapshot = ((ISnapshotManager)state).Snapshot!;
            Assert.NotNull(snapshot);
            byte[] expected = await File.ReadAllBytesAsync(Path.Combine(root, "db", $"{snapshot.Index}-{snapshot.Term}"));
            using MemoryStream copy = new();
            await snapshot.WriteToAsync(IAsyncBinaryWriter.Create(copy, new byte[4096]), CancellationToken.None);
            Assert.True(expected.Length > 131072);
            Assert.Equal(expected, copy.ToArray());
            string replica = Path.Combine(root, "peer");
            await using SlimPersistentState peer = new(Mode(replica, (mode + 1) % 5));
            await peer.RestoreAsync();
            await using WriteAheadLog receiver = new(new WriteAheadLog.Options { Location = Path.Combine(replica, "wal") }, peer);
            await receiver.InitializeAsync();
            await receiver.AppendAsync(new SnapshotBytes(copy.ToArray(), copy.Length), snapshot.Index, CancellationToken.None);
            ISnapshot installed = ((ISnapshotManager)peer).Snapshot!;
            Assert.Equal(snapshot.Index, installed.Index);
            Assert.Equal(snapshot.Term, installed.Term);
            Assert.Equal(body, peer.SlimDataState.KeyValues["body"].ToArray());
            Assert.False(peer.SlimDataState.KeyValues.ContainsKey("live"));
            Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(replica, "db", "2-1")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Concurrent_queue_turnover_and_refill_publish_standard_bytes_on_the_real_WAL(int mode)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        string[] names = ["left", "right"];
        var writers = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await using SlimPersistentState state = new(Mode(root, mode))
            {
                BeforeSnapshotFlush = (blocks, _) =>
                {
                    writers.Enqueue(blocks);
                    return Task.CompletedTask;
                }
            };
            await state.RestoreAsync();
            await using WriteAheadLog wal = new(new WriteAheadLog.Options { Location = Path.Combine(root, "wal") }, state);
            await wal.InitializeAsync();
            int first = 0, next = 0;
            byte[] expected = [];
            for (int step = 1; step <= 37; step++)
            {
                bool push = step <= 8 || step > 14;
                bool pop = step is >= 9 and <= 14 or > 18;
                var producer = new LogEntry<ListLeftPushBatchCommand>
                {
                    Term = 1,
                    Command = new ListLeftPushBatchCommand
                    {
                        Items = names.SelectMany(name => Enumerable.Range(next, push ? 8 : 0).Select(i =>
                            new ListLeftPushBatchCommand.BatchItem
                            {
                                Key = name, Identifier = $"{name}-{i:D5}", Value = new byte[4096],
                                NowTicks = 100, RetryTimeout = 60, Retries = [], HttpStatusCodesWorthRetrying = []
                            })).ToList()
                    }
                };
                var consumer = new LogEntry<ListCallbackBatchCommand>
                {
                    Term = 1,
                    Command = new ListCallbackBatchCommand
                    {
                        Items = names.Select(name => new ListCallbackBatchCommand.BatchItem
                        {
                            Key = name, NowTicks = 101,
                            CallbackElements = Enumerable.Range(first, pop ? 8 : 0)
                                .Select(i => new CallbackElement($"{name}-{i:D5}", SlimDataInterpreter.DeleteFromQueueCode)).ToList()
                        }).ToList()
                    }
                };
                // Race the two appenders. Every pair ends at a snapshot boundary.
                long[] indexes = await Task.WhenAll(
                    wal.AppendAsync(producer, deadline.Token).AsTask(),
                    wal.AppendAsync(consumer, deadline.Token).AsTask());
                await wal.CommitAsync(indexes.Max(), deadline.Token);
                await wal.WaitForApplyAsync(indexes.Max(), deadline.Token);
                if (push) next += 8;
                if (pop) first += 8;
                if (step > 1)
                {
                    ISnapshot committed = ((ISnapshotManager)state).Snapshot!;
                    Assert.Equal(2L * (step - 1), committed.Index);
                    Assert.Equal(1, committed.Term);
                    Assert.Equal(expected, await File.ReadAllBytesAsync(Path.Combine(root, "db", $"{committed.Index}-1"), deadline.Token));
                }
                var frozen = state.SlimDataState.Capture();
                Assert.All(names, name => Assert.Equal(next - first, frozen.Indexes[name].Count));
                if (step > 18) Assert.Equal(48, next - first);
                using MemoryStream standard = new();
                await SlimDataSnapshotSerializer.WriteAsync(IAsyncBinaryWriter.Create(standard, new byte[65536]),
                    frozen, deadline.Token);
                expected = standard.ToArray();
            }
            Assert.Equal(36, state.SnapshotTotals.Count);
            bool[] paths = writers.Take(36).ToArray();
            Assert.Equal(36, paths.Length);
            if (mode == 4 && state.SnapshotPath.Clones > 0 && state.SnapshotPath.Clones == state.SnapshotPath.Attempts)
                Assert.Equal(Enumerable.Range(1, 36).Select(i => i is >= 2 and <= 10 or 12 or >= 16 and <= 20 or 22 or 26 or 34), paths);
            if (mode < 4) Assert.All(paths, blocks => Assert.Equal(mode is 2 or 3, blocks));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task SetAsync(WriteAheadLog wal, string key, byte[] value)
    {
        long index = await wal.AppendAsync(new LogEntry<AddKeyValueCommand>
        {
            Term = 1,
            Command = new AddKeyValueCommand { Operation = KeyValueOperation.Set, Key = key, Value = value }
        }, CancellationToken.None);
        await wal.CommitAsync(index, CancellationToken.None);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        await wal.WaitForApplyAsync(index, deadline.Token);
    }

    [Fact]
    public async Task Startup_with_no_complete_snapshot_fails_without_starting_an_empty_state()
    {
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(Path.Combine(root, "db"));
        string incomplete = Path.Combine(root, "db", "10-1");
        await File.WriteAllBytesAsync(incomplete, new byte[4]);
        try
        {
            await using SlimPersistentState state = new(root);
            await Assert.ThrowsAsync<InvalidDataException>(() => state.RestoreAsync().AsTask());
            Assert.Throws<InvalidOperationException>(() => ((ISnapshotManager)state).Snapshot);
            Assert.Equal(new byte[4], await File.ReadAllBytesAsync(incomplete));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(4, 12, false)]
    [InlineData(4, 4, false)]
    [InlineData(12, 12, true)]
    public async Task Only_a_complete_successful_snapshot_is_published(int bytes, long declaredLength, bool publish)
    {
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            await using SlimPersistentState state = new(root);
            await state.RestoreAsync();
            await using WriteAheadLog wal = new(new WriteAheadLog.Options { Location = Path.Combine(root, "wal") }, state);
            await wal.InitializeAsync();
            Exception? failure = await Record.ExceptionAsync(async () =>
                await wal.AppendAsync(new SnapshotBytes(new byte[bytes], declaredLength), 10, CancellationToken.None));
            Assert.Equal(publish, failure is null);
            string destination = Path.Combine(root, "db", "10-1");
            Assert.Equal(publish, File.Exists(destination));
            if (publish)
                Assert.Equal(new byte[12], await File.ReadAllBytesAsync(destination));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_snapshot_does_not_publish_a_truncated_final_file(bool cancel)
    {
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(Path.Combine(root, "db"));
        string previous = Path.Combine(root, "db", "1-1");
        byte[] emptySnapshot = new byte[12];
        await File.WriteAllBytesAsync(previous, emptySnapshot);
        try
        {
            await using SlimPersistentState state = new(root);
            await state.RestoreAsync();
            await using WriteAheadLog wal = new(new WriteAheadLog.Options { Location = Path.Combine(root, "wal") }, state);
            await wal.InitializeAsync();
            using CancellationTokenSource cancellation = new();
            Exception? failure = await Record.ExceptionAsync(async () =>
                await wal.AppendAsync(new InterruptedSnapshot(cancel, cancellation), 10, cancellation.Token));

            Assert.NotNull(failure);
            Assert.False(File.Exists(Path.Combine(root, "db", "10-1")),
                "A failed snapshot transfer must not publish an index/term file that startup could select.");
            Assert.Equal(emptySnapshot, await File.ReadAllBytesAsync(previous));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class InterruptedSnapshot(bool cancel, CancellationTokenSource cancellation) : IRaftLogEntry
    {
        private static readonly byte[] Prefix = new byte[4];
        public long Term => 1;
        public int? CommandId => null;
        public bool IsConfiguration => false;
        public bool IsSnapshot => true;
        public bool IsReusable => false;
        public long? Length => 12;

        public async ValueTask WriteToAsync<TWriter>(TWriter writer, CancellationToken token)
            where TWriter : notnull, IAsyncBinaryWriter
        {
            await writer.Invoke(Prefix, token);
            if (cancel)
            {
                await cancellation.CancelAsync();
                cancellation.Token.ThrowIfCancellationRequested();
            }
            throw new IOException("Injected snapshot-copy failure after a prefix.");
        }
    }

    private sealed class SnapshotBytes(byte[] bytes, long declaredLength) : IRaftLogEntry
    {
        public long Term => 1;
        public int? CommandId => null;
        public bool IsConfiguration => false;
        public bool IsSnapshot => true;
        public bool IsReusable => true;
        public long? Length => declaredLength;
        public ValueTask WriteToAsync<TWriter>(TWriter writer, CancellationToken token)
            where TWriter : notnull, IAsyncBinaryWriter => writer.Invoke(bytes, token);
    }
}
