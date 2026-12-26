using Microsoft.AspNetCore.Connections;
using DotNext.Net.Cluster.Consensus.Raft;
using Microsoft.Extensions.Options;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using SlimFaas.Scaling;

namespace SlimFaas.Endpoints;

public sealed class StatusLeader(IRaftCluster cluster, IOptions<SlimFaasOptions> options,
    INamespaceProvider namespaceProvider, IMasterService? master = null, ScalingDiagnosticsStore? diagnostics = null,
    TimeProvider? clock = null)
{
    // Reuse the Live Stream peer poll. Only the current leader can supply decisions.
    private sealed record PeerSnapshot(string Leader, long Session, long ReadStarted, Dictionary<string, ScalingSummary> Items);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private volatile PeerSnapshot? _peer;

    internal Dictionary<string, ScalingSummary>? LocalScaling() =>
        master?.IsMaster == true ? diagnostics?.GetSummaries() : null;

    internal bool NeedsScaling(string leader, long session) =>
        !Fresh(_peer, leader, session, options.Value.StatusStream.StateIntervalMilliseconds);

    internal void ReceivedScaling(string leader, long session, long readStarted, Dictionary<string, ScalingSummary>? items) =>
        _peer = items is null ? null : new(leader, session, readStarted, items);

    internal long Timestamp() => _clock.GetTimestamp();

    internal Dictionary<string, ScalingSummary>? ScalingFor(string? leader, long session)
    {
        if (LocalScaling() is { } local) return local;
        var peer = _peer;
        var settings = options.Value.StatusStream;
        long maxAge = 3L * Math.Max(settings.StateIntervalMilliseconds, settings.PeerSyncIntervalMilliseconds);
        return Fresh(peer, leader, session, maxAge) ? peer!.Items : null;
    }

    private bool Fresh(PeerSnapshot? peer, string? leader, long session, long maxAge) =>
        peer is not null && session != 0 && peer.Session == session && peer.Leader == leader &&
        _clock.GetElapsedTime(peer.ReadStarted).TotalMilliseconds < maxAge;

    public string? FindLeader(IList<PodInformation> pods) => FindLeader(
        (cluster.Leader?.EndPoint as UriEndPoint)?.Uri, pods,
        options.Value.BaseSlimDataUrl, namespaceProvider.CurrentNamespace);

    internal static string? FindLeader(Uri? leader, IList<PodInformation> pods, string baseUrl, string ns)
    {
        if (leader is null) return null;
        var matches = pods.Where(p => Uri.TryCreate(SlimDataEndpoint.Get(p, baseUrl, ns), UriKind.Absolute, out var endpoint)
            && Uri.Compare(endpoint, leader, UriComponents.SchemeAndServer | UriComponents.Path,
                UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0).ToArray();
        return matches.Length == 1 ? matches[0].Name : null;
    }
}
