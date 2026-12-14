using System.Collections.Concurrent;
using System.Net.Sockets;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas;

/// <summary>One cleartext protocol observation per function in this runtime namespace. No application request is used as a probe.</summary>
public sealed class FunctionProtocolDiscovery
{
    internal sealed record Observation(bool? Http2, long Timestamp);
    private readonly ConcurrentDictionary<string, Task<Observation>> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly Func<string, int, CancellationToken, Task<bool?>> _probe;
    private HashSet<string> _functions = new(StringComparer.Ordinal);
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
    internal Task<Observation> Resolve(string functionName, Uri destination)
    {
        if (_entries.TryGetValue(functionName, out var current) && IsCurrent(current)) return current;
        lock (_gate)
        {
            if (_entries.TryGetValue(functionName, out current) && IsCurrent(current)) return current;
            if (_clock.GetElapsedTime(_lastSweep) >= TimeSpan.FromMinutes(1))
            {
                foreach (var item in _entries)
                    if (!IsCurrent(item.Value)) _entries.TryRemove(item);
                _lastSweep = _clock.GetTimestamp();
            }
            return _entries[functionName] = ProbeAsync(destination);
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

    private async Task<Observation> ProbeAsync(Uri destination)
    {
        Interlocked.Increment(ref _probing);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            bool? http2 = await _probe(destination.IdnHost, destination.Port, timeout.Token).ConfigureAwait(false);
            return new Observation(http2, _clock.GetTimestamp());
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            // A timeout or reset is inconclusive. Use HTTP/1.1 provisionally and recheck soon.
            return new Observation(null, _clock.GetTimestamp());
        }
        finally { Interlocked.Decrement(ref _probing); }
    }

    internal void Forget(string functionName, Task<Observation> observed) =>
        _entries.TryRemove(new KeyValuePair<string, Task<Observation>>(functionName, observed));

    internal void ConfirmHttp11(string functionName, Task<Observation> observed) =>
        _entries.TryUpdate(functionName, Task.FromResult(new Observation(false, _clock.GetTimestamp())), observed);

    // Keep the result across scaling, including scale to zero. A function can return on another IP and port.
    internal void Update(DeploymentsInformations deployments, SlimFaasOptions options, string namespaceName)
    {
        var functions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in deployments.Functions)
        {
            if (function.PodType == PodType.WebSocket ||
                function.Configuration.HttpTransport is not { Protocol: FunctionHttpProtocol.Auto, UseTls: false })
                continue;

            string name = function.Deployment;
            functions.Add(name);
            // Bound speculative work during rollouts. Demand always shares the in-flight probe.
            if (_entries.ContainsKey(name) || Volatile.Read(ref _probing) >= 16) continue;
            foreach (var pod in function.Pods)
            {
                if (pod.Ready != true || pod.IsTerminating) continue;
                string url = SlimDataEndpoint.Get(pod, options.BaseFunctionUrl, namespaceName);
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp)
                {
                    _ = Resolve(name, uri);
                    break;
                }
            }
        }

        foreach (string name in _functions)
            if (!functions.Contains(name))
                _entries.TryRemove(name, out _);
        _functions = functions;
    }
}
