using SlimData;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas;

/// <summary>One cleartext protocol observation per function in this runtime namespace. No application request is used as a probe.</summary>
public sealed class FunctionProtocolDiscovery
{
    private HashSet<string> _functions = [with(StringComparer.Ordinal)];
    internal H2cProtocolCache Cache { get; }

    public FunctionProtocolDiscovery() => Cache = new();

    internal FunctionProtocolDiscovery(TimeProvider clock, Func<string, int, CancellationToken, Task<bool?>> probe) =>
        Cache = new H2cProtocolCache(clock, probe);

    internal Task<H2cProtocolCache.Observation> Resolve(string functionName, Uri destination) =>
        Cache.Resolve(functionName, destination);

    // Keep the result across scaling, including scale to zero. A function can return on another IP and port.
    internal void Update(DeploymentsInformations deployments, SlimFaasOptions options, string namespaceName)
    {
        HashSet<string> functions = [with(StringComparer.Ordinal)];
        foreach (DeploymentInformation function in deployments.Functions)
        {
            if (function.PodType == PodType.WebSocket ||
                function.Configuration.HttpTransport is not { Protocol: FunctionHttpProtocol.Auto, UseTls: false })
                continue;

            string name = function.Deployment;
            functions.Add(name);
            // Bound speculative work during rollouts. Demand always shares the in-flight probe.
            if (Cache.CanWarm(name))
                WarmFirstReadyPod(function, options.BaseFunctionUrl, namespaceName);
        }

        _functions.ExceptWith(functions);
        foreach (string name in _functions)
            Cache.Remove(name);
        _functions = functions;
    }

    private void WarmFirstReadyPod(DeploymentInformation function, string template, string namespaceName)
    {
        foreach (PodInformation pod in function.Pods)
        {
            if (pod.Ready != true || pod.IsTerminating) continue;
            string url = SlimDataEndpoint.Get(pod, template, namespaceName);
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttp) continue;

            _ = Resolve(function.Deployment, uri);
            return;
        }
    }
}
