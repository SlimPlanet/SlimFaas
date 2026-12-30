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
        Assert.Throws<SlimDataUnavailableException>(() => gate.Begin("a", 0));
        gate.Observe(true, true);
        using (gate.Begin("a", 0)) { }
        clock.Now += 6;
        gate.Observe(true, false);
        Assert.Throws<SlimDataUnavailableException>(() => gate.Begin("a", 0));
        gate.Observe(true, true);
        using (gate.Begin("a", 0)) { }
        gate.Observe(false, false);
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
