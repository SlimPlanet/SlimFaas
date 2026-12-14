using System.Collections.Concurrent;
using System.Net.Sockets;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas;

/// <summary>Local protocol observations for cleartext function endpoints. No application request is used as a probe.</summary>
public sealed class FunctionProtocolDiscovery
{
    internal readonly record struct Destination(string Host, int Port)
    {
        internal Destination(Uri uri) : this(uri.IdnHost, uri.Port) { }
    }

    internal sealed record Observation(bool? Http2, long Timestamp);
    private readonly ConcurrentDictionary<Destination, Task<Observation>> _entries = new();
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly Func<string, int, CancellationToken, Task<bool?>> _probe;
    private Dictionary<Destination, (string Name, string Generation)> _ready = [];
    private long _lastSweep;
    private int _probing;

    public FunctionProtocolDiscovery() : this(TimeProvider.System, H2cProbe.DetectAsync) { }

    internal FunctionProtocolDiscovery(TimeProvider clock, Func<string, int, CancellationToken, Task<bool?>> probe)
    {
        _clock = clock;
        _probe = probe;
        _lastSweep = clock.GetTimestamp();
    }

    // Only the wait belongs to the caller. Cancelling one stream must not cancel discovery for other streams.
    internal Task<Observation> Resolve(Destination destination)
    {
        if (_entries.TryGetValue(destination, out var current) && IsCurrent(current)) return current;
        lock (_gate)
        {
            if (_entries.TryGetValue(destination, out current) && IsCurrent(current)) return current;
            if (_clock.GetElapsedTime(_lastSweep) >= TimeSpan.FromMinutes(1))
            {
                foreach (var item in _entries)
                    if (!IsCurrent(item.Value)) _entries.TryRemove(item);
                _lastSweep = _clock.GetTimestamp();
            }
            return _entries[destination] = ProbeAsync(destination);
        }
    }

    private bool IsCurrent(Task<Observation> task)
    {
        if (!task.IsCompleted) return true;
        if (!task.IsCompletedSuccessfully) return false;
        var result = task.Result;
        return _clock.GetElapsedTime(result.Timestamp) <
               (result.Http2.HasValue ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(5));
    }

    private async Task<Observation> ProbeAsync(Destination destination)
    {
        Interlocked.Increment(ref _probing);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            bool? http2 = await _probe(destination.Host, destination.Port, timeout.Token).ConfigureAwait(false);
            return new Observation(http2, _clock.GetTimestamp());
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            // A timeout or reset is inconclusive. Use HTTP/1.1 provisionally and recheck soon.
            return new Observation(null, _clock.GetTimestamp());
        }
        finally { Interlocked.Decrement(ref _probing); }
    }

    internal void Invalidate(Destination destination) => _entries.TryRemove(destination, out _);

    internal void Forget(Destination destination, Task<Observation> observed) =>
        _entries.TryRemove(new KeyValuePair<Destination, Task<Observation>>(destination, observed));

    internal void ConfirmHttp11(Destination destination, Task<Observation> observed) =>
        _entries.TryUpdate(destination, Task.FromResult(new Observation(false, _clock.GetTimestamp())), observed);

    // Called by the serialized replica sync loop. A reused IP can belong to a different process or pod.
    internal void Update(DeploymentsInformations deployments, SlimFaasOptions options, string namespaceName)
    {
        var ready = new Dictionary<Destination, (string Name, string Generation)>();
        foreach (var function in deployments.Functions)
        {
            if (function.PodType == PodType.WebSocket ||
                function.Configuration.HttpTransport is not { Protocol: FunctionHttpProtocol.Auto, UseTls: false })
                continue;

            foreach (var pod in function.Pods)
            {
                if (pod.Ready != true || pod.IsTerminating) continue;
                AddEndpoint(pod, options.BaseFunctionUrl);
                if (options.BaseFunctionPodUrl != options.BaseFunctionUrl)
                    AddEndpoint(pod, options.BaseFunctionPodUrl);
            }
        }

        foreach (var (destination, identity) in _ready)
            if (!ready.TryGetValue(destination, out var current) || current != identity)
                Invalidate(destination);

        // Limit speculative work on large rollouts. Demand always uses the same in-flight probe.
        foreach (var (destination, identity) in ready)
        {
            if (Volatile.Read(ref _probing) >= 16) break;
            if (!_ready.TryGetValue(destination, out var previous) || identity != previous)
                _ = Resolve(destination);
        }
        _ready = ready;

        void AddEndpoint(PodInformation pod, string template)
        {
            string url = SlimDataEndpoint.Get(pod, template, namespaceName);
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp)
                ready[new Destination(uri)] = (pod.Name, pod.Uid ?? pod.ResourceVersion);
        }
    }
}
