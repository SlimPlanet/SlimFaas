using SlimData;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas;

/// <summary>One cleartext protocol observation per function in this runtime namespace. No application request is used as a probe.</summary>
public sealed class FunctionProtocolDiscovery
{
    private HashSet<string> _functions = new(StringComparer.Ordinal);
    internal H2cProtocolCache Cache { get; }

    public FunctionProtocolDiscovery() => Cache = new();

    internal FunctionProtocolDiscovery(TimeProvider clock, Func<string, int, CancellationToken, Task<bool?>> probe) =>
        Cache = new H2cProtocolCache(clock, probe);

    internal Task<H2cProtocolCache.Observation> Resolve(string functionName, Uri destination) =>
        Cache.Resolve(functionName, destination);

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
            if (!Cache.CanWarm(name)) continue;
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
                Cache.Remove(name);
        _functions = functions;
    }
}
