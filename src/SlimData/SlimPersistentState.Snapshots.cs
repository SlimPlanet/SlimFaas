// Snapshot lifecycle adapted from DotNext SimpleStateMachine, commit
// 0c1a6621a397494d8a6f633d8a5176752b5ec9e5, under the MIT license.
// Copyright (c) .NET Foundation and Contributors. See ThirdPartyNotices/DotNext.txt.

using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using DotNext.IO;
using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Net.Cluster.Consensus.Raft.StateMachine;
using SlimData.Commands;
using SlimData.ClusterFiles;

namespace SlimData;

public sealed partial class SlimPersistentState
{
    private const int SnapshotTransferBufferSize = 64 * 1024;
    private readonly DirectoryInfo _snapshotDirectory;
    private readonly CancellationToken _snapshotLifetimeToken;
    private readonly Task<SnapshotPersistence> _snapshotSentinel;
    [SuppressMessage("Usage", "CA2213", Justification = "Ownership is transferred with Interlocked.Exchange to DisposeSnapshotsAsync.")]
    private CancellationTokenSource? _snapshotLifetimeSource = new();
    private long _snapshotAppliedIndex;
    private volatile StateSnapshot? _committedSnapshot;
    private volatile Task<SnapshotPersistence>? _snapshottingProcess;
    private enum SnapshotMode { Standard, OverlappingFull, Incremental, SequentialBlocks, Adaptive }
    private readonly bool _traceSnapshotPath;
    private SnapshotReusePolicy? _reusePolicy;
    private readonly SnapshotMode _snapshotMode;
    private long _blocksWritten;
    internal long BlocksWritten => Volatile.Read(ref _blocksWritten);
    private long _overlappedEntries, _writerWaits, _cloneAttempts, _clones, _comparedBytes, _blockWriters;
    internal Func<bool, CancellationToken, Task>? BeforeSnapshotFlush { get; init; }

    internal (int Mode, long Overlap, long Waits, long Attempts, long Clones, long Compared, long Blocks) SnapshotPath =>
        ((int)_snapshotMode, Volatile.Read(ref _overlappedEntries),
         Volatile.Read(ref _writerWaits), Volatile.Read(ref _cloneAttempts), Volatile.Read(ref _clones),
         Volatile.Read(ref _comparedBytes), Volatile.Read(ref _blockWriters));
    private long _captureTime, _serializeTime, _flushTime, _publishTime, _restoreTime, _waitTime;
    private long _publishedBytes, _reusedBytes, _publishedCount;

    internal (long Capture, long Serialize, long Flush, long Publish, long Restore, long Wait,
        long Bytes, long Reused, long Count) SnapshotTotals =>
        (Volatile.Read(ref _captureTime), Volatile.Read(ref _serializeTime), Volatile.Read(ref _flushTime),
         Volatile.Read(ref _publishTime), Volatile.Read(ref _restoreTime), Volatile.Read(ref _waitTime),
         Volatile.Read(ref _publishedBytes), Volatile.Read(ref _reusedBytes), Volatile.Read(ref _publishedCount));

    private IEnumerable<StateSnapshot> EnumerateSnapshots()
        => _snapshotDirectory.EnumerateFiles("*-*", SearchOption.TopDirectoryOnly)
            .Select(static file => new StateSnapshot(file));

    /// <summary>Restores the newest complete snapshot before the WAL is opened.</summary>
    public async ValueTask RestoreAsync(CancellationToken token = default)
    {
        bool foundSnapshot = false;
        foreach (StateSnapshot candidate in EnumerateSnapshots().OrderByDescending(static value => value.Index))
        {
            token.ThrowIfCancellationRequested();
            foundSnapshot = true;
            try
            {
                await RestoreAsync(candidate.File, token).ConfigureAwait(false);
            }
            catch (EndOfStreamException exception)
            {
                // Older DotNext receivers promoted interrupted copies in finally.
                // Retain every rejected file; never start with empty state merely
                // because the newest on-disk snapshot is truncated.
                _logger?.LogTruncatedSnapshotRetained(exception, candidate.File.FullName, candidate.Index);
                continue;
            }
            _committedSnapshot = candidate;
            _snapshotAppliedIndex = candidate.Index;
            return;
        }
        if (foundSnapshot)
            throw new InvalidDataException("No complete SlimData snapshot is available; retained files require recovery.");
        _snapshotAppliedIndex = 0L;
    }

    ISnapshot? ISnapshotManager.Snapshot => _snapshotAppliedIndex >= 0L
        ? _committedSnapshot
        : throw new InvalidOperationException("The SlimData state machine has not been restored.");

    ValueTask ISnapshotManager.ReclaimGarbageAsync(long watermark, CancellationToken token)
    {
        foreach (StateSnapshot candidate in EnumerateSnapshots())
        {
            token.ThrowIfCancellationRequested();
            if (candidate.Index < watermark)
                candidate.File.Delete();
        }
        return ValueTask.CompletedTask;
    }

    ValueTask<long> IStateMachine.ApplyAsync(LogEntry entry, CancellationToken token)
        => _snapshotAppliedIndex >= entry.Index
            ? ValueTask.FromResult(_snapshotAppliedIndex)
            : entry.IsSnapshot ? InstallReceivedSnapshotAsync(entry, token) : ApplyAndSnapshotAsync(entry, token);

    private async ValueTask<long> ApplyAndSnapshotAsync(LogEntry entry, CancellationToken token)
    {
        if (_snapshotMode == SnapshotMode.Standard || _snapshottingProcess is { IsCompleted: true })
            await EndSnapshottingAsync(commit: true).ConfigureAwait(false);
        bool capture = await ApplyAsync(entry, token).ConfigureAwait(false);
        if (_snapshottingProcess is { IsCompleted: false })
            Interlocked.Increment(ref _overlappedEntries);
        if (capture)
        {
            // Bound retained state to one writer and the live immutable root.
            // Publication alone advances ISnapshotManager.Snapshot. Apply progress
            // can run ahead, but cannot move the durable WAL truncation point.
            await EndSnapshottingAsync(commit: true).ConfigureAwait(false);
            long start = Stopwatch.GetTimestamp();
            SlimDataStateSnapshot frozen = _state.Capture();
            long index = entry.Index;
            long term = entry.Term;
            Interlocked.Add(ref _captureTime, Stopwatch.GetElapsedTime(start).Ticks);
            Task<SnapshotPersistence> task = Task.Run(
                () => CreateSnapshotAsync(index, term, frozen, _snapshotLifetimeToken), CancellationToken.None);
            if (Interlocked.CompareExchange(ref _snapshottingProcess, task, null) is not null)
            {
                SnapshotPersistence abandoned = await task.ConfigureAwait(false);
                abandoned.Dispose();
                abandoned.Rollback();
                throw new ObjectDisposedException(nameof(SlimPersistentState));
            }
        }
        return _snapshotAppliedIndex = entry.Index;
    }

    private async Task EndSnapshottingAsync(bool commit)
    {
        if (_snapshottingProcess is not { } task)
            return;
        if (!task.IsCompleted)
            Interlocked.Increment(ref _writerWaits);
        long wait = Stopwatch.GetTimestamp();
        SnapshotPersistence writer = await task.ConfigureAwait(false);
        Interlocked.Add(ref _waitTime, Stopwatch.GetElapsedTime(wait).Ticks);
        writer.Dispose();
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _snapshottingProcess, null, task), task))
            return;
        if (commit)
        {
            long publish = Stopwatch.GetTimestamp();
            writer.Commit();
            _committedSnapshot = new StateSnapshot(writer.Destination);
            long publicationTicks = Stopwatch.GetElapsedTime(publish).Ticks;
            Interlocked.Add(ref _publishTime, publicationTicks);
            Interlocked.Add(ref _publishedBytes, writer.Destination.Length);
            Interlocked.Add(ref _reusedBytes, writer.ReusedBytes);
            Interlocked.Add(ref _blocksWritten, writer.Blocks?.WrittenBlocks ?? 0);
            Interlocked.Increment(ref _publishedCount);
            RecordPublication(writer, _committedSnapshot, publicationTicks);
        }
        else
        {
            writer.Rollback();
        }
    }

    private void RecordPublication(SnapshotPersistence writer, StateSnapshot snapshot, long publicationTicks)
    {
        QueueSnapshotBlocks? blocks = writer.Blocks;
        var outcome = _reusePolicy?.Published(writer.Choice, writer.Cloned,
            blocks?.ComparedBytes ?? 0, writer.ReusedBytes) ?? SnapshotReusePolicy.Outcome.Unchanged;
        if (_traceSnapshotPath && _logger?.IsEnabled(LogLevel.Information) == true)
        {
            SnapshotMode path = writer.Cloned ? SnapshotMode.Incremental
                : blocks is not null ? SnapshotMode.SequentialBlocks
                : _snapshotMode == SnapshotMode.Standard ? SnapshotMode.Standard : SnapshotMode.OverlappingFull;
            _logger.LogBenchmarkPublication(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Environment.ProcessId,
                snapshot.Index, snapshot.Term, (int)_snapshotMode, (int)path, writer.Choice, outcome,
                writer.CloneAttempted, writer.Cloned, blocks?.ComparedBytes ?? 0, writer.ReusedBytes,
                blocks?.ComparedBlocks ?? 0, blocks?.ReusedBlocks ?? 0, blocks?.WrittenBlocks ?? 0);
            if (writer.Measurement is { } sample)
                _logger.LogSnapshotMeasurement(Environment.ProcessId, snapshot.Index, sample.StartMilliseconds,
                    sample.SerializeTicks, sample.FlushTicks, publicationTicks, sample.LargestQueueOffset, writer.Destination.Length);
        }
    }

    private async Task<SnapshotPersistence> CreateSnapshotAsync(long index, long term,
        SlimDataStateSnapshot frozen, CancellationToken token)
    {
        string? source = _committedSnapshot?.File.FullName;
        var choice = _reusePolicy?.Choose(source is not null, QueueSnapshotBlocks.SupportsClone,
            frozen.Indexes.Values.Sum(static queue => queue.Bytes)) ?? SnapshotReusePolicy.Choice.Fixed;
        bool clone = _snapshotMode == SnapshotMode.Incremental || SnapshotReusePolicy.UsesClone(choice);
        SnapshotPersistence writer = new(SnapshotFile(index, term), 0L,
            incremental: clone || _snapshotMode == SnapshotMode.SequentialBlocks,
            source: clone ? source : null, choice: choice, measure: _traceSnapshotPath,
            unbuffered: _snapshotMode == SnapshotMode.SequentialBlocks);
        try
        {
            if (writer.CloneAttempted) Interlocked.Increment(ref _cloneAttempts);
            if (writer.Cloned) Interlocked.Increment(ref _clones);
            if (writer.Blocks is not null) Interlocked.Increment(ref _blockWriters);
            long start = Stopwatch.GetTimestamp();
            await PersistAsync(writer.Writer, frozen, writer.Blocks, writer.Measurement, token).ConfigureAwait(false);
            if (writer.Measurement is { } sample) sample.SerializeTicks = Stopwatch.GetElapsedTime(start).Ticks;
            if (writer.Blocks is { } blocks) Interlocked.Add(ref _comparedBytes, blocks.ComparedBytes);
            if (BeforeSnapshotFlush is { } beforeFlush)
                await beforeFlush(writer.Blocks is not null, token).ConfigureAwait(false);
            long flush = Stopwatch.GetTimestamp();
            await writer.FlushAsync(token).ConfigureAwait(false);
            long flushTicks = Stopwatch.GetElapsedTime(flush).Ticks;
            if (writer.Measurement is { } saved) saved.FlushTicks = flushTicks;
            Interlocked.Add(ref _flushTime, flushTicks);
            return writer;
        }
        catch
        {
            try { writer.Dispose(); }
            finally { writer.Rollback(); }
            throw;
        }
    }

    private FileInfo SnapshotFile(long index, long term)
        => new(Path.Combine(_snapshotDirectory.FullName, FormattableString.Invariant($"{index}-{term}")));

    private async ValueTask<long> InstallReceivedSnapshotAsync(LogEntry entry, CancellationToken token)
    {
        await EndSnapshottingAsync(commit: false).ConfigureAwait(false);
        SnapshotPersistence writer = new(SnapshotFile(entry.Index, entry.Term), entry.Length.GetValueOrDefault());
        try
        {
            await entry.WriteToAsync(writer.Writer, token).ConfigureAwait(false);
            await writer.FlushAsync(token).ConfigureAwait(false);
            if (entry.Length is { } length && writer.Length != length)
                throw new EndOfStreamException("The received snapshot does not match its declared length.");
            token.ThrowIfCancellationRequested();
            writer.Dispose();
            // Decode into detached state before publishing either the file or
            // the in-memory payload. A complete transport is not proof that its
            // body is a valid application snapshot.
            SlimDataStateSnapshot restored = await ReadSnapshotAsync(writer.TemporaryFile, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // Only a complete, flushed copy becomes visible under index-term.
            writer.Commit();
            PublishRestoredSnapshot(restored, writer.Destination.Length);
        }
        catch
        {
            try { writer.Dispose(); }
            finally { writer.Rollback(); }
            throw;
        }
        _committedSnapshot = new StateSnapshot(writer.Destination);
        if (_reusePolicy is not null) _reusePolicy = new();
        return _snapshotAppliedIndex = entry.Index;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return Interlocked.Exchange(ref _snapshotLifetimeSource, null) is { } source
            ? DisposeSnapshotsAsync(source)
            : ValueTask.CompletedTask;
    }

    private async ValueTask DisposeSnapshotsAsync(CancellationTokenSource source)
    {
        using (source)
        {
            await source.CancelAsync().ConfigureAwait(false);
        }
        Task<SnapshotPersistence>? task = Interlocked.Exchange(ref _snapshottingProcess, _snapshotSentinel);
        if (task is not null && !ReferenceEquals(task, _snapshotSentinel))
        {
            await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (task.IsFaulted && _logger?.IsEnabled(LogLevel.Error) == true)
                _logger.LogSnapshotCreationFailedDuringShutdown(task.Exception!);
            if (task.IsCompletedSuccessfully)
            {
                SnapshotPersistence writer = await task.ConfigureAwait(false);
                try { writer.Dispose(); }
                finally { writer.Rollback(); }
            }
        }
    }

    private sealed class SnapshotPersistence : IDisposable
    {
        private readonly string _temporaryPath;
        private readonly FileStream _stream;
        internal FileInfo Destination { get; }
        internal FileInfo TemporaryFile => new(_temporaryPath);
        internal IAsyncBinaryWriter Writer { get; }
        internal long Length => _stream.Position;

        internal SnapshotMeasurement? Measurement { get; }
        internal SnapshotReusePolicy.Choice Choice { get; }
        internal bool CloneAttempted { get; }
        internal bool Cloned { get; }
        internal QueueSnapshotBlocks? Blocks { get; }
        internal long ReusedBytes => Blocks?.ReusedBytes ?? 0;
        internal SnapshotPersistence(FileInfo destination, long preallocationSize, bool incremental = false,
            string? source = null, SnapshotReusePolicy.Choice choice = SnapshotReusePolicy.Choice.Fixed,
            bool measure = false, bool unbuffered = false)
        {
            Choice = choice;
            Destination = destination;
            // No '-' in temporary names: startup enumerates only index-term.
            _temporaryPath = Path.Combine(destination.DirectoryName!, Guid.NewGuid().ToString("N") + ".tmp");
            CloneAttempted = incremental && source is not null && QueueSnapshotBlocks.SupportsClone;
            bool cloned = CloneAttempted && QueueSnapshotBlocks.CloneMac(source, _temporaryPath);
            _stream = new FileStream(_temporaryPath, new FileStreamOptions
            {
                Mode = cloned ? FileMode.Open : FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                BufferSize = unbuffered ? 1 : SnapshotTransferBufferSize,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                PreallocationSize = preallocationSize
            });
            try
            {
                if (incremental)
                {
                    Cloned = cloned || (CloneAttempted && QueueSnapshotBlocks.CloneLinux(source, _stream));
                    if (Cloned || choice == SnapshotReusePolicy.Choice.Fixed)
                        Blocks = new QueueSnapshotBlocks(Cloned ? _stream : null);
                }
                if (measure) Measurement = new(_stream);
                Writer = IAsyncBinaryWriter.Create(_stream, new byte[SnapshotTransferBufferSize]);
            }
            catch
            {
                Dispose();
                Rollback();
                throw;
            }
        }

        internal async Task FlushAsync(CancellationToken token)
        {
            if (Blocks is not null) _stream.SetLength(_stream.Position);
            await _stream.FlushAsync(token).ConfigureAwait(false);
            _stream.Flush(flushToDisk: true);
        }
        internal void Commit()
        {
            File.Move(_temporaryPath, Destination.FullName, overwrite: true);
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
                new FileDurability(true).FlushDirectory(Destination.DirectoryName!);
            Destination.Refresh();
        }
        internal void Rollback() => File.Delete(_temporaryPath);
        public void Dispose()
        {
            Blocks?.Dispose();
            _stream.Dispose();
        }
    }

    private sealed class StateSnapshot : ISnapshot
    {
        internal FileInfo File { get; }
        public long Index { get; }
        public long Term { get; }
        long? IDataTransferObject.Length => File.Length;
        bool IDataTransferObject.IsReusable => true;

        internal StateSnapshot(FileInfo file)
        {
            string[] parts = file.Name.Split('-');
            if (parts.Length != 2)
                throw new InvalidDataException("Invalid SlimData snapshot filename.");
            Index = long.Parse(parts[0], CultureInfo.InvariantCulture);
            Term = long.Parse(parts[1], CultureInfo.InvariantCulture);
            File = file;
        }

        public async ValueTask WriteToAsync<TWriter>(TWriter writer, CancellationToken token)
            where TWriter : IAsyncBinaryWriter
        {
            await using FileStream stream = File.Open(new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
                BufferSize = SnapshotTransferBufferSize,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            });
            byte[] buffer = ArrayPool<byte>.Shared.Rent(SnapshotTransferBufferSize);
            try
            {
                int count;
                while ((count = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
                    await writer.Invoke(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
