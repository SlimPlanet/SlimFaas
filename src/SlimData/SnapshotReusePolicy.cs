namespace SlimData;

// Local benchmark only. The single writer chooses once, before creating its
// temporary file. Only publication on the apply path can change this history.
internal sealed class SnapshotReusePolicy
{
    internal const int MinimumBytes = 64 * 1024;
    internal enum Choice { Fixed, NoSource, Unsupported, Small, FirstProbe, Continue, Sequential, PeriodicProbe }
    internal enum Outcome { Unchanged, CloneFailed, Insufficient, FirstLow, FallBack, Resume }

    private bool _started, _sequential, _low;
    private int _skipped;

    internal Choice Choose(bool source, bool supported, long queueBytes)
    {
        if (!source) return Choice.NoSource;
        if (!supported) return Choice.Unsupported;
        if (queueBytes < MinimumBytes) return Choice.Small;
        if (!_started) return Choice.FirstProbe;
        if (!_sequential) return Choice.Continue;
        return _skipped == 7 ? Choice.PeriodicProbe : Choice.Sequential;
    }

    internal static bool UsesClone(Choice choice) =>
        choice is Choice.FirstProbe or Choice.Continue or Choice.PeriodicProbe;

    internal Outcome Published(Choice choice, bool cloned, long compared, long reused)
    {
        if (choice == Choice.Sequential) _skipped++;
        if (!UsesClone(choice)) return Outcome.Unchanged;
        _skipped = 0;
        // A failed clone has already used B. Back off further filesystem
        // attempts independently of the reuse ratio (e.g. no FICLONE).
        if (!cloned)
        {
            _started = _sequential = true;
            _low = false;
            return Outcome.CloneFailed;
        }
        _started = true;
        if (compared < MinimumBytes) return Outcome.Insufficient;
        double ratio = (double)reused / compared;
        if (_sequential)
        {
            if (ratio <= 0.30) return Outcome.Unchanged;
            _sequential = false;
            return Outcome.Resume;
        }
        if (ratio >= 0.10)
        {
            _low = false;
            return Outcome.Unchanged;
        }
        if (!_low)
        {
            _low = true;
            return Outcome.FirstLow;
        }
        _low = false;
        _sequential = true;
        return Outcome.FallBack;
    }
}
