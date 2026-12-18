namespace SlimFaas.Tests;

public class HistoryHttpMemoryServiceTests
{
    [Fact]
    public void GetTicksLastCall_DefaultsToZero()
    {
        HistoryHttpMemoryService historyHttpMemoryService = new HistoryHttpMemoryService();
        Assert.Equal(0L, historyHttpMemoryService.GetTicksLastCall("test"));
    }

    [Fact]
    public void GetTicksLastCall_RetrievesCachedValue()
    {
        HistoryHttpMemoryService historyHttpMemoryService = new HistoryHttpMemoryService();
        historyHttpMemoryService.SetTickLastCall("test", 1L);
        Assert.Equal(1L, historyHttpMemoryService.GetTicksLastCall("test"));
    }

    [Fact]
    public void GetTicksLastCall_ConcurrentWrites()
    {
        HistoryHttpMemoryService historyHttpMemoryService = new HistoryHttpMemoryService();
        Parallel.For(0, 1000, i => { historyHttpMemoryService.SetTickLastCall("test", i); });
        Assert.True(historyHttpMemoryService.GetTicksLastCall("test") < 1000);
        Assert.True(historyHttpMemoryService.GetTicksLastCall("test") >= 0);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(10L)]
    [InlineData(long.MaxValue)]
    public void Reconciliation_cannot_replace_a_request_that_arrived_after_sampling(long prior)
    {
        var history = new HistoryHttpMemoryService();
        if (prior != 0) history.SetTickLastCall("test", prior);
        long observed = history.GetTicksLastCall("test");
        history.SetTickLastCall("test", 30);
        history.MergeObservation("test", observed, 20);
        Assert.Equal(30, history.GetTicksLastCall("test"));
    }

    [Fact]
    public void ActiveCalls_AreCountedAndCanRefreshTheLastCallTimestamp()
    {
        var history = new HistoryHttpMemoryService();

        history.BeginActiveCall("test");
        history.BeginActiveCall("test");
        long refreshed = history.GetTicksLastCall("test") + 1;
        history.RefreshActiveCall("test", refreshed);
        history.RefreshActiveCall("test", refreshed - 1);

        Assert.True(history.HasActiveCalls("test"));
        Assert.Equal(refreshed, history.GetTicksLastCall("test"));

        history.EndActiveCall("test");
        Assert.True(history.HasActiveCalls("test"));

        history.EndActiveCall("test");
        Assert.False(history.HasActiveCalls("test"));

        long completedTicks = history.GetTicksLastCall("test");
        history.RefreshActiveCall("test", completedTicks + 1);
        Assert.Equal(completedTicks, history.GetTicksLastCall("test"));
    }
}
