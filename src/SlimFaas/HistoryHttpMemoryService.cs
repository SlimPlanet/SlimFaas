using System.Collections.Concurrent;

namespace SlimFaas;

public class HistoryHttpMemoryService
{
    private readonly ConcurrentDictionary<string, long> _local = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _activeCalls = new(StringComparer.Ordinal);

    // A follower's last pass cannot authorize a reduction after election.
    // Standalone users without a synchronization worker have no such gate.
    internal sealed record ActivityView(HashSet<string> Functions, CancellationToken Leadership, CancellationToken Consensus)
    {
        internal static readonly ActivityView Pending = new([], new(true), default);
        internal bool Covers(string name) =>
            !Leadership.IsCancellationRequested && !Consensus.IsCancellationRequested && Functions.Contains(name);
    }

    private volatile ActivityView? _view;
    internal ActivityView? View => _view;
    internal void InvalidateView() => _view = ActivityView.Pending;

    internal void ConfirmView(string[] names, CancellationToken leadership, CancellationToken consensus)
    {
        if (leadership.IsCancellationRequested || consensus.IsCancellationRequested)
        {
            InvalidateView();
            return;
        }

        if (_view is { } view && view.Leadership == leadership && view.Consensus == consensus &&
            view.Functions.Count == names.Length && Array.TrueForAll(names, view.Functions.Contains)) return;
        _view = new(new(names, StringComparer.Ordinal), leadership, consensus);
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
