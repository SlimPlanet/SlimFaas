using System.Collections.Concurrent;
using SlimData.Commands;
using SlimFaas.Database;

namespace SlimFaas;

public class HistoryHttpMemoryService
{
    private readonly ConcurrentDictionary<string, long> _local = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _activeCalls = new(StringComparer.Ordinal);

    public HistoryHttpMemoryService() : this(TimeProvider.System) { }
    internal HistoryHttpMemoryService(TimeProvider clock) => Clock = clock;
    internal TimeProvider Clock { get; }

    // A follower's last pass cannot authorize a reduction after election.
    // Standalone users without a synchronization worker have no such gate.
    internal sealed class ActivityView(HashSet<string> functions, long started, TimeSpan lifetime,
        CancellationToken leadership, CancellationToken consensus)
    {
        internal static readonly ActivityView Pending = new([], 0, default, new(true), default);
        private long _started = started;
        internal CancellationToken Leadership => leadership;
        internal CancellationToken Consensus => consensus;
        internal bool Covers(string name) => functions.Contains(name);
        internal bool Matches(string[] names) =>
            functions.Count == names.Length && Array.TrueForAll(names, functions.Contains);
        internal bool Current(TimeProvider clock) => !leadership.IsCancellationRequested &&
            !consensus.IsCancellationRequested && clock.GetElapsedTime(Volatile.Read(ref _started)) < lifetime;
        internal void Renew(long timestamp) => Volatile.Write(ref _started, timestamp);
    }

    private volatile ActivityView? _view;
    internal ActivityView? View => _view is { } view ? view.Current(Clock) ? view : ActivityView.Pending : null;
    internal void InvalidateView() => _view = ActivityView.Pending;

    internal void ConfirmView(string[] names, CancellationToken leadership, CancellationToken consensus,
        long? started = null, int delayMilliseconds = 500)
    {
        if (leadership.IsCancellationRequested || consensus.IsCancellationRequested)
        {
            InvalidateView();
            return;
        }

        // A slow pass cannot make old observations fresh by completing late.
        long timestamp = started ?? Clock.GetTimestamp();
        if (View is { } view && view.Leadership == leadership && view.Consensus == consensus && view.Matches(names))
        {
            view.Renew(timestamp);
            return;
        }
        var lifetime = TimeSpan.FromMilliseconds(Math.Max(3000, 3L * delayMilliseconds));
        _view = new(new(names, StringComparer.Ordinal), timestamp, lifetime, leadership, consensus);
    }

    // A follower only releases a completed delivery after its own key is
    // applied. Another function's successful pass cannot certify this one.
    internal Func<SlimDataPayload>? ReadApplied { get; set; }
    internal string[] PendingCalls()
    {
        var applied = ReadApplied?.Invoke();
        long now = DateTime.UtcNow.Ticks;
        List<string>? pending = null;
        foreach (var (name, count) in _activeCalls)
            if (count > 0 || applied is null ||
                GetTicksLastCall(name) > SlimDataService.ActivityTick(applied.Value, name, now))
                (pending ??= []).Add(name);
        return pending?.ToArray() ?? [];
    }

    public long GetTicksLastCall(string functionName) =>
        _local.TryGetValue(functionName, out long value) ? value : 0L;

    public void SetTickLastCall(string functionName, long ticks) =>
        _local[functionName] = ticks;

    internal void MergeObservation(string functionName, long observed, long replacement)
    {
        if (!_local.TryUpdate(functionName, replacement, observed) && observed == 0)
            _local.TryAdd(functionName, replacement);
    }

    public void BeginActiveCall(string functionName)
    {
        _activeCalls.AddOrUpdate(functionName, 1, static (_, current) => current + 1);
        SetTickLastCall(functionName, DateTime.UtcNow.Ticks);
    }

    public void EndActiveCall(string functionName)
    {
        SetTickLastCall(functionName, DateTime.UtcNow.Ticks);
        _activeCalls.AddOrUpdate(
            functionName,
            0,
            static (_, current) => current > 0 ? current - 1 : 0);
    }

    public bool HasActiveCalls(string functionName) =>
        _activeCalls.TryGetValue(functionName, out int count) && count > 0;

    public void RefreshActiveCall(string functionName, long ticks)
    {
        long observed = GetTicksLastCall(functionName);
        if (observed < ticks && HasActiveCalls(functionName))
            MergeObservation(functionName, observed, ticks);
    }
}
