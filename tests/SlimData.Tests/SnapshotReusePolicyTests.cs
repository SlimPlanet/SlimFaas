using Choice = SlimData.SnapshotReusePolicy.Choice;
using Outcome = SlimData.SnapshotReusePolicy.Outcome;

namespace SlimData.Tests;

public sealed class SnapshotReusePolicyTests
{
    [Fact]
    public void Only_significant_published_pairs_advance_the_low_streak()
    {
        var policy = new SnapshotReusePolicy();
        Choice Plan() => policy.Choose(true, true, 100000);
        Outcome Commit(long reused, long compared = 100000) => policy.Published(Plan(), true, compared, reused);
        Assert.Equal(Choice.NoSource, policy.Choose(false, true, 100000));
        Assert.Equal(Choice.Unsupported, policy.Choose(true, false, 100000));
        Assert.Equal(Choice.Small, policy.Choose(true, true, 65535));
        Assert.Equal(Choice.FirstProbe, Plan());
        // Abandoning a planned writer has no effect.
        Assert.Equal(Choice.FirstProbe, Plan());
        Assert.Equal(Outcome.FirstLow, Commit(9999));
        Assert.Equal(Outcome.Unchanged, Commit(10000));
        Assert.Equal(Outcome.FirstLow, Commit(0, 65536));
        Assert.Equal(Outcome.Insufficient, Commit(0, 0));
        Assert.Equal(Outcome.Insufficient, Commit(65535, 65535));
        Assert.Equal(Outcome.FallBack, Commit(0));
        Assert.Equal(Choice.Sequential, Plan());
    }

    [Fact]
    public void Only_significant_periodic_probes_back_off_and_resume_resets_the_interval()
    {
        var policy = new SnapshotReusePolicy();
        Choice Plan() => policy.Choose(true, true, 100000);
        Outcome Commit(long reused) => policy.Published(Plan(), true, 100000, reused);
        void WaitForProbe(int interval)
        {
            for (int i = 1; i < interval; i++)
            {
                policy.Published(policy.Choose(false, true, 100000), false, 0, 0);
                Assert.Equal(Choice.Sequential, Plan());
                policy.Published(Plan(), false, 0, 0);
            }
            Assert.Equal(Choice.PeriodicProbe, Plan());
        }
        Assert.Equal(Outcome.FirstLow, Commit(0));
        Assert.Equal(Outcome.FallBack, Commit(0));
        WaitForProbe(2);
        Assert.Equal(Outcome.Insufficient, policy.Published(Plan(), true, 65535, 0));
        foreach (int interval in new[] { 2, 4, 8, 16, 16 })
        {
            WaitForProbe(interval);
            Assert.Equal(Outcome.Unchanged, Commit(30000));
        }
        WaitForProbe(16);
        Assert.Equal(Outcome.Resume, Commit(30001));
        Assert.Equal(Outcome.FirstLow, Commit(0));
        Assert.Equal(Outcome.FallBack, Commit(0));
        WaitForProbe(2);
    }

    [Fact]
    public void Failed_clone_backs_off_and_only_a_strong_probe_resumes_cloning()
    {
        var policy = new SnapshotReusePolicy();
        Choice Plan() => policy.Choose(true, true, 100000);
        Assert.Equal(Outcome.CloneFailed, policy.Published(Plan(), false, 0, 0));
        foreach (long reused in new long[] { 30000, 30001 })
        {
            for (int i = 0; i < (reused == 30000 ? 7 : 3); i++)
            {
                policy.Published(policy.Choose(true, true, 1), false, 0, 0);
                Assert.Equal(Choice.Sequential, Plan());
                policy.Published(Plan(), false, 0, 0);
            }
            Assert.Equal(Choice.PeriodicProbe, Plan());
            Assert.Equal(reused > 30000 ? Outcome.Resume : Outcome.Unchanged,
                policy.Published(Plan(), true, 100000, reused));
        }
        Assert.Equal(Choice.Continue, Plan());
    }
}
