using Microsoft.AspNetCore.Http;
using SlimData;
using SlimFaas.Middleware;
using SlimFaas.Options;

namespace SlimFaas.Tests;

public sealed class AsyncAdmissionGateTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Now;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Now;
    }

    [Fact]
    public void FilesPressureDoesNotBlockInlineAndRecoveryRequiresHeadroom()
    {
        var clock = new Clock();
        var gate = new AsyncAdmissionGate(new() { MinFreeDiskBytes = 100, MaxFileBytes = 120 },
            _ => throw new InvalidOperationException(), clock);
        gate.Observe(true, true);
        using var hot = gate.Begin("a", 0);
        Assert.Throws<SlimDataUnavailableException>(() => hot.ReserveFile(60));
        gate.StorageSample(155);
        Assert.Throws<AsyncAdmissionRejectedException>(() => hot.ReserveFile(60));
        using var inline = gate.Begin("b", 50);
        inline.SizeInline(82);
        gate.StorageSample(119);
        Assert.Throws<AsyncAdmissionRejectedException>(() => hot.ReserveFile(1));
        gate.StorageSample(200);
        string id = hot.ReserveFile(100);
        Assert.Equal(id, hot.ReserveFile(100));
        Assert.Equal((0L, 100L), gate.FileUsage);
        gate.BodyChanged(id, 100);
        gate.BodyChanged(id, 100);
        hot.Dispose();
        Assert.Equal((100L, 0L), gate.FileUsage);
        using var next = gate.Begin("a", 0);
        Assert.Throws<AsyncAdmissionRejectedException>(() => next.ReserveFile(21));
        gate.BodyChanged(id, null);
        gate.StorageSample(201);
        next.ReserveFile(30);
        next.Dispose();
        Assert.Equal((0L, 0L), gate.FileUsage);
        clock.Now += 6;
        gate.Observe(true, true);
        using var stale = gate.Begin("b", 0);
        Assert.Throws<SlimDataUnavailableException>(() => stale.ReserveFile(1));
    }

    [Fact]
    public void FilePressureRecoversEvenWhenDiskIsBetweenItsWatermarks()
    {
        var gate = new AsyncAdmissionGate(new() { MinFreeDiskBytes = 100, MaxFileBytes = 8 },
            _ => (0, 0), TimeProvider.System);
        gate.Observe(true, true);
        gate.StorageSample(120);
        using var first = gate.Begin("a", 0);
        string id = first.ReserveFile(8);
        gate.BodyChanged(id, 8);
        using var second = gate.Begin("a", 0);
        Assert.Throws<AsyncAdmissionRejectedException>(() => second.ReserveFile(1));
        gate.BodyChanged(id, null);
        gate.StorageSample(120);
        second.ReserveFile(8);
        Assert.Equal((0L, 8L), gate.FileUsage);
    }

    [Fact]
    public void DrainingMessagesCanResumeWithoutASeparateBytePressureEpisode()
    {
        int count = 4;
        var gate = new AsyncAdmissionGate(new() { MaxQueueMessages = 4, MaxQueueBytes = 100 },
            _ => (count, 80), TimeProvider.System);
        gate.Observe(true, true);
        Assert.Throws<AsyncAdmissionRejectedException>(() => gate.Begin("a", 1));
        count = 2;
        using var resumed = gate.Begin("a", 20);
        Assert.Throws<AsyncAdmissionRejectedException>(() => gate.Begin("a", 1));
    }

    [Fact]
    public void InventoryNeverResurrectsAConcurrentDelete()
    {
        var gate = new AsyncAdmissionGate(new() { MaxFileBytes = 16 }, _ => (0, 0), TimeProvider.System);
        string id = DataFileKeys.CreateInternalOffloadId();
        gate.BodyChanged(id, null);
        gate.ExistingBody(id, 50);
        gate.ExistingBody("public", 50);
        gate.StorageSample(1024);
        Assert.Equal((0L, 0L), gate.FileUsage);
    }

    [Fact]
    public async Task RestartCountsRetainedFilesUntilTheRepositoryDeletesThem()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var disk = new SlimData.ClusterFiles.DiskFileRepository(directory.FullName,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SlimData.ClusterFiles.DiskFileRepository>.Instance);
            string id = DataFileKeys.CreateInternalOffloadId();
            using var body = new MemoryStream(new byte[64]);
            var saved = await disk.SaveAsync(id, body, "application/octet-stream", false, null, CancellationToken.None);
            var gate = new AsyncAdmissionGate(new() { MaxFileBytes = 64 }, _ => (0, 0), TimeProvider.System);
            using var service = new AsyncAdmissionStorage(gate, disk);
            await service.StartAsync(CancellationToken.None);
            try
            {
                for (int i = 0; i < 200 && gate.FileUsage.Retained == 0; i++) await Task.Delay(10);
                Assert.Equal(64, gate.FileUsage.Retained);
                await disk.DeleteVersionAsync(id, saved.Sha256Hex, CancellationToken.None);
                Assert.Equal(0, gate.FileUsage.Retained);
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    disk.SaveAsync(id, body, "application/octet-stream", false, null, cancelled.Token));
                Assert.Empty(directory.EnumerateFiles("*.bin"));
                Assert.Empty(directory.EnumerateFiles("*.tmp.*"));
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void DefaultsAreOffAndInvalidThresholdsFailValidation()
    {
        Assert.False(new AsyncAdmissionOptions().Enabled);
        Assert.False(new AsyncAdmissionOptions { MaxQueueMessages = -1 }.Valid);
        Assert.False(new AsyncAdmissionOptions { MaxQueueBytes = -1 }.Valid);
        Assert.False(new AsyncAdmissionOptions { ResumePercent = 100 }.Valid);
        Assert.False(new AsyncAdmissionOptions { ResumePercent = 0 }.Valid);
    }

    [Fact]
    public void StartupRestoreAndStalledApplyFailClosedUntilCaughtUp()
    {
        var clock = new Clock();
        var gate = new AsyncAdmissionGate(new() { MaxQueueMessages = 1 }, _ => (0, 0), clock);
        gate.Observe(true, false);
        Assert.False(gate.Started);
        Assert.Throws<SlimDataUnavailableException>(() => gate.Begin("a", 0));
        gate.Observe(true, true);
        using (gate.Begin("a", 0)) { }
        clock.Now += 6;
        gate.Observe(true, false);
        Assert.Throws<SlimDataUnavailableException>(() => gate.Begin("a", 0));
        gate.Observe(true, true);
        using (gate.Begin("a", 0)) { }
        gate.Observe(false, false);
        Assert.True(gate.Started);
        Assert.Throws<SlimDataUnavailableException>(() => gate.Begin("a", 0));
    }

    [Fact]
    public async Task HighWatermarkAndResumeArePerFunction()
    {
        int count = 4;
        var gate = new AsyncAdmissionGate(new() { MaxQueueMessages = 4, ResumePercent = 50 },
            key => key == "hot" ? (count, 0) : (0, 0), TimeProvider.System);
        gate.Observe(true, true);
        var context = new DefaultHttpContext();
        await SlimDataCapacityErrorHandler.InvokeAsync(context, _ =>
        {
            using var refused = gate.Begin("hot", 0);
            return Task.CompletedTask;
        });
        Assert.Equal(429, context.Response.StatusCode);
        Assert.Equal("1", context.Response.Headers.RetryAfter.ToString());
        Assert.False(context.Response.Headers.ContainsKey(SlimQueuesWorker.SlimfaasElementId));
        count = 3;
        Assert.Throws<AsyncAdmissionRejectedException>(() => gate.Begin("hot", 0));
        using var healthy = gate.Begin("healthy", 0);
        count = 2;
        using var recovered = gate.Begin("hot", 0);
    }

    [Fact]
    public void SerializedInlineValueIsCheckedAndCancellationReleasesReservationExactlyOnce()
    {
        var gate = new AsyncAdmissionGate(new() { MaxQueueBytes = 100 }, _ => (0, 0), TimeProvider.System);
        gate.Observe(true, true);
        using (var pending = gate.Begin("hot", 0))
        {
            pending.SizeInline(90);
            Assert.Throws<AsyncAdmissionRejectedException>(() => gate.Begin("hot", 11));
            pending.Dispose();
        }
        using var replacement = gate.Begin("hot", 99);
        Assert.Throws<AsyncAdmissionRejectedException>(() => replacement.SizeInline(101));
    }

    [Fact]
    public async Task ThreeLaggingGatewaysLimitTheirOwnReservations()
    {
        var leases = new System.Collections.Concurrent.ConcurrentBag<AsyncAdmissionGate.Lease>();
        var gates = Enumerable.Range(0, 3).Select(_ => new AsyncAdmissionGate(
            new() { MaxQueueMessages = 5 }, _ => (3, 0), TimeProvider.System)).ToArray();
        foreach (var gate in gates) gate.Observe(true, true);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Task.Run(() =>
            {
                try { leases.Add(gates[i % 3].Begin("hot", 0)); }
                catch (AsyncAdmissionRejectedException) { }
            })));
            Assert.Equal(6, leases.Count);
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
    }
}
