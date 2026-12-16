using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas;

internal static class SlimFaasPeerEndpoint
{
    internal static Uri? Resolve(PodInformation pod, SlimFaasOptions options, string ns, bool preferH2c = false)
    {
        var applicationPod = pod with { EndpointUrl = null };
        if (options.BaseFunctionPodUrl.Contains("{pod_port}", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(SlimDataEndpoint.Get(pod, options.BaseSlimDataUrl, ns), UriKind.Absolute, out var raft)) return null;
            var ports = pod.Ports?.Where(port => port != raft.Port &&
                (options.PrivatePort is null || port == options.PrivatePort)).Distinct().ToList();
            if (ports is not { Count: > 0 }) return null;
            if (preferH2c && options.PrivatePort is null &&
                options.BaseFunctionPodUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                // LocalClusterManifest.NodePorts advertises [raft, http, h2c].
                // In Kubernetes only select a declared, locally configured listener.
                int preferred = options.Orchestrator == "Process" && pod.Ports is [_, _, var local]
                    ? local : ports.FirstOrDefault(options.H2cPorts.Contains);
                if (ports.Remove(preferred)) ports.Insert(0, preferred);
            }
            applicationPod = applicationPod with { Ports = ports };
        }
        return Uri.TryCreate(SlimDataEndpoint.Get(applicationPod, options.BaseFunctionPodUrl, ns), UriKind.Absolute, out var endpoint)
            ? endpoint : null;
    }
}
