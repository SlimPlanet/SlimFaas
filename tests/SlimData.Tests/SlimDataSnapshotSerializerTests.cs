using System.Collections.Immutable;
using System.Text;
using DotNext.IO;
using DotNext.Text;
using SlimData.Commands;

namespace SlimData.Tests;

/// <summary>
/// The snapshot body must stay byte-identical to the historical format (older nodes read
/// it and ignore what follows); the reserved IP of each queue try travels in a trailer
/// that older readers never reach and that current readers treat as optional.
/// </summary>
public sealed class SlimDataSnapshotSerializerTests
{
    private static readonly long Now = new DateTime(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc).Ticks;

    [Fact]
    public async Task Round_trip_restores_the_reserved_ip_of_every_try()
    {
        var snapshot = CreateSnapshot();

        var restored = await ReadAsync(await WriteAsync(snapshot));

        var first = restored.Queues["queue-a"];
        Assert.Equal(["a-1", "a-2", "a-3"], first.Select(e => e.Id));
        Assert.Equal(["10.0.0.1", "10.0.0.2"], first[0].RetryQueueElements.Select(t => t.ReservedIp));
        Assert.Empty(first[1].RetryQueueElements);
        Assert.Equal([""], first[2].RetryQueueElements.Select(t => t.ReservedIp));
        Assert.Equal(["10.0.1.9"], restored.Queues["queue-b"][0].RetryQueueElements.Select(t => t.ReservedIp));

        // The rest of the try is intact.
        var attempt = first[0].RetryQueueElements[1];
        Assert.Equal("tx-a-1-2", attempt.IdTransaction);
        Assert.Equal(Now + 2, attempt.StartTimeStamp);
        Assert.Equal(Now + 3, attempt.EndTimeStamp);
        Assert.Equal(503, attempt.HttpCode);

        Assert.Equal("value", Encoding.UTF8.GetString(restored.KeyValues["key"].Span));
        Assert.Equal("field-value", Encoding.UTF8.GetString(restored.Hashsets["hash"]["field"].Span));
    }

    [Fact]
    public async Task Body_is_byte_identical_to_the_legacy_format_so_older_readers_ignore_the_trailer()
    {
        var snapshot = CreateSnapshot();

        var current = await WriteAsync(snapshot);
        var legacy = await WriteLegacyAsync(snapshot);

        Assert.True(current.Length > legacy.Length);
        Assert.Equal(legacy, current[..legacy.Length]);
        Assert.Equal(SlimDataSnapshotSerializer.TrailerMagic, BitConverter.ToUInt32(current, legacy.Length));
    }

    [Fact]
    public async Task Legacy_snapshot_without_trailer_is_restored_with_empty_reserved_ips()
    {
        var snapshot = CreateSnapshot();

        var restored = await ReadAsync(await WriteLegacyAsync(snapshot));

        var first = restored.Queues["queue-a"];
        Assert.Equal(["a-1", "a-2", "a-3"], first.Select(e => e.Id));
        Assert.Equal(["", ""], first[0].RetryQueueElements.Select(t => t.ReservedIp));
        Assert.Equal("tx-a-1-2", first[0].RetryQueueElements[1].IdTransaction);
        Assert.Equal("value", Encoding.UTF8.GetString(restored.KeyValues["key"].Span));
        Assert.Equal("field-value", Encoding.UTF8.GetString(restored.Hashsets["hash"]["field"].Span));
    }

    [Fact]
    public async Task Empty_snapshot_round_trips()
    {
        var restored = await ReadAsync(await WriteAsync(SlimDataStateSnapshot.Empty));

        Assert.Empty(restored.KeyValues);
        Assert.Empty(restored.Queues);
        Assert.Empty(restored.Hashsets);
    }

    [Fact]
    public async Task Truncated_trailer_is_rejected()
    {
        var bytes = await WriteAsync(CreateSnapshot());

        await Assert.ThrowsAsync<EndOfStreamException>(() => ReadAsync(bytes[..^3]).AsTask());
    }

    /// <summary>
    /// A stream that ends after 1 to 3 trailer bytes is a truncated new-format snapshot,
    /// not a legacy one: accepting it would silently reset every reserved IP.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Partial_trailer_header_is_rejected_instead_of_being_read_as_legacy(int trailerBytes)
    {
        var snapshot = CreateSnapshot();
        var bodyLength = (await WriteLegacyAsync(snapshot)).Length;
        var bytes = (await WriteAsync(snapshot))[..(bodyLength + trailerBytes)];

        await Assert.ThrowsAsync<EndOfStreamException>(() => ReadAsync(bytes).AsTask());
    }

    [Fact]
    public async Task Every_truncation_inside_the_trailer_is_rejected()
    {
        var snapshot = CreateSnapshot();
        var bodyLength = (await WriteLegacyAsync(snapshot)).Length;
        var full = await WriteAsync(snapshot);

        for (var length = bodyLength + 1; length < full.Length; length++)
        {
            var error = await Record.ExceptionAsync(() => ReadAsync(full[..length]).AsTask());
            Assert.True(
                error is EndOfStreamException,
                $"Truncation at {length} of {full.Length} bytes: {error?.GetType().Name ?? "accepted"}");
        }
    }

    /// <summary>
    /// Same boundary on the real 0.84.0 file: restored, given a reserved IP, written by the
    /// current serializer, then truncated 1 to 3 bytes into the trailer. The rewritten body
    /// has the same length as the file (dictionaries may enumerate in another order).
    /// </summary>
    [Fact]
    public async Task Real_0_84_0_snapshot_rewritten_with_a_partial_trailer_is_rejected()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Snapshots", "v0.84.0-6-0.snapshot");
        Assert.True(File.Exists(fixture), $"Missing fixture {fixture}");
        var legacy = await File.ReadAllBytesAsync(fixture);

        var restored = await ReadAsync(legacy);
        var attempt = Assert.Single(restored.Queues["pinned-queue"][0].RetryQueueElements);
        Assert.Equal(string.Empty, attempt.ReservedIp);
        attempt.ReservedIp = "10.42.0.7";
        var bodyLength = (await WriteLegacyAsync(restored)).Length;
        Assert.Equal(legacy.Length, bodyLength);
        var current = await WriteAsync(restored);
        Assert.True(current.Length > bodyLength);

        Assert.Equal("10.42.0.7", Assert.Single((await ReadAsync(current)).Queues["pinned-queue"][0].RetryQueueElements).ReservedIp);
        Assert.Equal(string.Empty, Assert.Single((await ReadAsync(current[..bodyLength])).Queues["pinned-queue"][0].RetryQueueElements).ReservedIp);
        for (var extra = 1; extra <= 3; extra++)
        {
            var truncated = current[..(bodyLength + extra)];
            await Assert.ThrowsAsync<EndOfStreamException>(() => ReadAsync(truncated).AsTask());
        }
    }

    [Fact]
    public async Task Data_after_the_trailer_is_rejected()
    {
        var bytes = (await WriteAsync(CreateSnapshot())).Concat("JUNK"u8.ToArray()).ToArray();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(bytes).AsTask());
        Assert.Contains("after the SlimData snapshot trailer", error.Message);
    }

    [Fact]
    public async Task Trailer_with_unknown_magic_is_rejected()
    {
        var snapshot = CreateSnapshot();
        var bytes = (await WriteLegacyAsync(snapshot)).Concat(Encoding.ASCII.GetBytes("JUNK")).ToArray();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(bytes).AsTask());
        Assert.Contains("after the SlimData snapshot body", error.Message);
    }

    [Fact]
    public async Task Trailer_with_mismatched_try_count_is_rejected()
    {
        var snapshot = CreateSnapshot();
        var bytes = (await WriteLegacyAsync(snapshot))
            .Concat(BitConverter.GetBytes(SlimDataSnapshotSerializer.TrailerMagic))
            .Concat(BitConverter.GetBytes(SlimDataSnapshotSerializer.TrailerVersion))
            .Concat(BitConverter.GetBytes(1))
            .ToArray();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(bytes).AsTask());
        Assert.Contains("describes 1 queue tries but the body holds 4", error.Message);
    }

    [Fact]
    public async Task Trailer_with_unsupported_version_is_rejected()
    {
        var snapshot = CreateSnapshot();
        var bytes = (await WriteLegacyAsync(snapshot))
            .Concat(BitConverter.GetBytes(SlimDataSnapshotSerializer.TrailerMagic))
            .Concat(BitConverter.GetBytes(SlimDataSnapshotSerializer.TrailerVersion + 1))
            .ToArray();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(bytes).AsTask());
        Assert.Contains("trailer version", error.Message);
    }

    // ---------------------------------------------------------------- helpers

    [Fact]
    public async Task Batched_queue_bytes_match_legacy_with_retries_utf8_and_large_values()
    {
        var source = CreateSnapshot();
        int[] lengths = [0, 1, 127, 128, 4096, 16383, 16384, 32698, 32767, 32768, 32769, 65490, 65536, 70000];
        var entries = lengths.Select((length, i) => new QueueElement(
            new byte[length], $"é-🚀-{i}", Now + i, 60, [2, 4], [], [500, 504])).ToImmutableArray();
        var snapshot = new SlimDataStateSnapshot(source.Hashsets, source.KeyValues, source.Queues.Add("mixed", entries));
        byte[] expected = await WriteAsync(snapshot);
        await using var stream = new MemoryStream();
        using var blocks = new QueueSnapshotBlocks(null);
        await SlimDataSnapshotSerializer.WriteAsync(IAsyncBinaryWriter.Create(stream, new byte[256]),
            snapshot, CancellationToken.None, blocks);
        Assert.True(blocks.WrittenBlocks > 0);
        Assert.Equal(0, blocks.ComparedBytes);
        Assert.Equal(0, blocks.ReusedBytes);
        Assert.Equal(expected, stream.ToArray());
    }

    [Fact]
    public async Task Private_clone_skips_only_matching_ranges_and_truncates_a_longer_predecessor()
    {
        var source = CreateSnapshot();
        var entries = Enumerable.Range(0, 2500).Select(i => Element($"row-{i}")).ToImmutableArray();
        var snapshot = new SlimDataStateSnapshot(source.Hashsets, source.KeyValues, source.Queues.Add("many", entries));
        byte[] expected = await WriteAsync(snapshot);
        string path = Path.GetTempFileName();
        try
        {
            byte[] previous = [.. expected, 42, 43];
            previous[10000] ^= 1;
            await File.WriteAllBytesAsync(path, previous);
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                using var blocks = new QueueSnapshotBlocks(stream);
                await SlimDataSnapshotSerializer.WriteAsync(IAsyncBinaryWriter.Create(stream, new byte[65536]),
                    snapshot, CancellationToken.None, blocks);
                Assert.True(blocks.ComparedBlocks > blocks.ReusedBlocks);
                Assert.True(blocks.ReusedBlocks > 0);
                Assert.InRange(blocks.ReusedBytes, 4096L, expected.LongLength - 4096);
                stream.SetLength(stream.Position);
                await stream.FlushAsync();
            }
            Assert.Equal(expected, await File.ReadAllBytesAsync(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Published_queue_bytes_drive_switches_across_refill_and_concurrent_turnover_without_restart()
    {
        var policy = new SnapshotReusePolicy();
        var queues = new[] { new System.Collections.Concurrent.ConcurrentQueue<QueueElement>(),
            new System.Collections.Concurrent.ConcurrentQueue<QueueElement>() };
        int id = 0;
        byte[] previous = [];
        var source = CreateSnapshot();
        var transitions = new List<int>();
        var probes = new List<int>();
        string path = Path.GetTempFileName();
        void Produce()
        {
            foreach (var queue in queues)
                for (int i = 0; i < 8; i++)
                    queue.Enqueue(new QueueElement(new byte[4096], $"id-{++id:D5}", Now, 60, [], [], []));
        }
        void Consume()
        {
            foreach (var queue in queues)
                for (int i = 0; i < 8; i++) Assert.True(queue.TryDequeue(out _));
        }
        try
        {
            for (int step = 1; step <= 36; step++)
            {
                if (step <= 8 || step is > 14 and <= 18) Produce();
                else if (step <= 14) Consume();
                else
                {
                    await Task.WhenAll(Task.Run(Produce), Task.Run(Consume));
                    Assert.All(queues, queue => Assert.Equal(48, queue.Count));
                }
                var frozen = new SlimDataStateSnapshot(source.Hashsets, source.KeyValues,
                    source.Queues.Add("hot", [.. queues[0]]).Add("second", [.. queues[1]]));
                var choice = policy.Choose(previous.Length > 0, true, frozen.Indexes.Values.Sum(q => q.Bytes));
                bool clone = SnapshotReusePolicy.UsesClone(choice);
                if (choice == SnapshotReusePolicy.Choice.PeriodicProbe) probes.Add(step);
                // Supply the same private input bytes on filesystems without cloning.
                await File.WriteAllBytesAsync(path, clone ? previous : []);
                await using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
                {
                    using var blocks = clone ? new QueueSnapshotBlocks(stream) : null;
                    await SlimDataSnapshotSerializer.WriteAsync(IAsyncBinaryWriter.Create(stream, new byte[65536]),
                        frozen, CancellationToken.None, blocks);
                    stream.SetLength(stream.Position);
                    await stream.FlushAsync();
                    var outcome = policy.Published(choice, clone, blocks?.ComparedBytes ?? 0, blocks?.ReusedBytes ?? 0);
                    if (outcome is SnapshotReusePolicy.Outcome.FallBack or SnapshotReusePolicy.Outcome.Resume)
                        transitions.Add(step);
                }
                previous = await File.ReadAllBytesAsync(path);
                Assert.Equal(await WriteAsync(frozen), previous);
            }
            Assert.Equal([10, 18, 20], transitions);
            Assert.Equal([18, 28, 36], probes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Refill_after_a_long_drain_can_wait_for_a_periodic_probe_despite_stable_offsets()
    {
        var policy = new SnapshotReusePolicy();
        var source = CreateSnapshot();
        var values = Enumerable.Range(0, 256).Select(i =>
            new QueueElement(new byte[4096], $"id-{i:D5}", Now, 60, [], [], [])).ToArray();
        string path = Path.GetTempFileName();
        var probes = new List<int>();
        byte[] previous = [];
        try
        {
            for (int step = 0; step <= 52; step++)
            {
                int removed = Math.Min(step, 40);
                int added = Math.Max(0, step - 40);
                var items = values.Skip(removed).Take(100 - removed + added).ToImmutableArray();
                var frozen = new SlimDataStateSnapshot(source.Hashsets,
                    source.KeyValues.SetItem("key", new byte[128 + removed]),
                    source.Queues.Add("hot", items).Add("other", items));
                var choice = policy.Choose(previous.Length > 0, true, frozen.Indexes.Values.Sum(q => q.Bytes));
                if (choice == SnapshotReusePolicy.Choice.PeriodicProbe) probes.Add(step);
                bool clone = SnapshotReusePolicy.UsesClone(choice);
                await File.WriteAllBytesAsync(path, clone ? previous : []);
                await using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
                {
                    using var blocks = clone ? new QueueSnapshotBlocks(stream) : null;
                    await SlimDataSnapshotSerializer.WriteAsync(IAsyncBinaryWriter.Create(stream, new byte[65536]),
                        frozen, CancellationToken.None, blocks);
                    stream.SetLength(stream.Position);
                    await stream.FlushAsync();
                    var outcome = policy.Published(choice, clone, blocks?.ComparedBytes ?? 0, blocks?.ReusedBytes ?? 0);
                    if (step == 42) Assert.Equal(SnapshotReusePolicy.Outcome.Resume, outcome);
                    if (step == 41) Assert.Equal(SnapshotReusePolicy.Choice.Sequential, choice);
                }
                previous = await File.ReadAllBytesAsync(path);
                Assert.Equal(await WriteAsync(frozen), previous);
            }
            Assert.Equal([10, 18, 26, 34, 42], probes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SlimDataStateSnapshot CreateSnapshot()
    {
        var queues = ImmutableDictionary<string, ImmutableArray<QueueElement>>.Empty
            .Add("queue-a",
            [
                Element("a-1",
                    new QueueHttpTryElement(Now, "tx-a-1-1", Now + 1, 500, "10.0.0.1"),
                    new QueueHttpTryElement(Now + 2, "tx-a-1-2", Now + 3, 503, "10.0.0.2")),
                Element("a-2"),
                Element("a-3", new QueueHttpTryElement(Now + 4, "tx-a-3-1")),
            ])
            .Add("queue-b", [Element("b-1", new QueueHttpTryElement(Now + 5, "tx-b-1-1", reservedIp: "10.0.1.9"))]);

        return new SlimDataStateSnapshot(
            ImmutableDictionary<string, ImmutableDictionary<string, ReadOnlyMemory<byte>>>.Empty
                .Add("hash", ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty
                    .Add("field", Encoding.UTF8.GetBytes("field-value"))),
            ImmutableDictionary<string, ReadOnlyMemory<byte>>.Empty
                .Add("key", Encoding.UTF8.GetBytes("value")),
            queues);
    }

    private static QueueElement Element(string id, params QueueHttpTryElement[] tries) => new(
        Encoding.UTF8.GetBytes($"payload-{id}"),
        id,
        Now - TimeSpan.TicksPerSecond,
        httpTimeoutSeconds: 30,
        [2, 4],
        [.. tries],
        [500, 503]);

    private static async Task<byte[]> WriteAsync(SlimDataStateSnapshot snapshot)
    {
        await using var stream = new MemoryStream();
        var writer = IAsyncBinaryWriter.Create(stream, new byte[256]);
        await SlimDataSnapshotSerializer.WriteAsync(writer, snapshot, CancellationToken.None);
        await stream.FlushAsync();
        return stream.ToArray();
    }

    private static async ValueTask<SlimDataStateSnapshot> ReadAsync(byte[] bytes)
    {
        await using var stream = new MemoryStream(bytes);
        var reader = IAsyncBinaryReader.Create(stream, new byte[256]);
        return await SlimDataSnapshotSerializer.ReadAsync(reader, CancellationToken.None);
    }

    /// <summary>Byte-for-byte replica of the snapshot format written by releases up to 0.84.</summary>
    private static async Task<byte[]> WriteLegacyAsync(SlimDataStateSnapshot snapshot)
    {
        await using var stream = new MemoryStream();
        var writer = IAsyncBinaryWriter.Create(stream, new byte[256]);
        var encoding = new EncodingContext(Encoding.UTF8, false);
        var token = CancellationToken.None;

        await writer.WriteLittleEndianAsync(snapshot.KeyValues.Count, token);
        foreach (var (key, value) in snapshot.KeyValues)
        {
            await writer.EncodeAsync(key.AsMemory(), encoding, LengthFormat.LittleEndian, token);
            await writer.WriteAsync(value, LengthFormat.Compressed, token);
        }

        await writer.WriteLittleEndianAsync(snapshot.Queues.Count, token);
        foreach (var (queueKey, queue) in snapshot.Queues)
        {
            await writer.EncodeAsync(queueKey.AsMemory(), encoding, LengthFormat.LittleEndian, token);
            await writer.WriteLittleEndianAsync(queue.Length, token);
            foreach (var item in queue)
            {
                await writer.WriteAsync(item.Value, LengthFormat.Compressed, token);
                await writer.EncodeAsync(item.Id.AsMemory(), encoding, LengthFormat.LittleEndian, token);
                await writer.WriteBigEndianAsync(item.InsertTimeStamp, token);
                await writer.WriteLittleEndianAsync(item.HttpTimeoutSeconds, token);
                await writer.WriteLittleEndianAsync(item.TimeoutRetriesSeconds.Length, token);
                foreach (var retry in item.TimeoutRetriesSeconds)
                    await writer.WriteLittleEndianAsync(retry, token);
                await writer.WriteLittleEndianAsync(item.RetryQueueElements.Length, token);
                foreach (var retry in item.RetryQueueElements)
                {
                    await writer.WriteBigEndianAsync(retry.StartTimeStamp, token);
                    await writer.WriteBigEndianAsync(retry.EndTimeStamp, token);
                    await writer.WriteLittleEndianAsync(retry.HttpCode, token);
                    await writer.EncodeAsync(retry.IdTransaction.AsMemory(), encoding, LengthFormat.LittleEndian, token);
                }
                await writer.WriteLittleEndianAsync(item.HttpStatusRetries.Count, token);
                foreach (var statusCode in item.HttpStatusRetries)
                    await writer.WriteLittleEndianAsync(statusCode, token);
            }
        }

        await writer.WriteLittleEndianAsync(snapshot.Hashsets.Count, token);
        foreach (var (hashsetKey, hashset) in snapshot.Hashsets)
        {
            await writer.EncodeAsync(hashsetKey.AsMemory(), encoding, LengthFormat.LittleEndian, token);
            await writer.WriteLittleEndianAsync(hashset.Count, token);
            foreach (var (key, value) in hashset)
            {
                await writer.EncodeAsync(key.AsMemory(), encoding, LengthFormat.LittleEndian, token);
                await writer.WriteAsync(value, LengthFormat.Compressed, token);
            }
        }

        await stream.FlushAsync();
        return stream.ToArray();
    }
}
