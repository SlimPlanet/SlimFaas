using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas;

internal static class SlimFaasPeerEndpoint
{
    internal static Uri? Resolve(PodInformation pod, SlimFaasOptions options, string ns, bool preferH2c = false, int? exclude = null)
    {
        var applicationPod = pod with { EndpointUrl = null };
        if (options.BaseFunctionPodUrl.Contains("{pod_port}", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(SlimDataEndpoint.Get(pod, options.BaseSlimDataUrl, ns), UriKind.Absolute, out var raft)) return null;
            var ports = pod.Ports?.Where(port => port != raft.Port &&
                (options.PrivatePort is null || port == options.PrivatePort)).Distinct().ToList();
            if (ports is not { Count: > 0 }) return null;
            if (options.PrivatePort is null && ports.Count > 1 && exclude is { } failed) ports.Remove(failed);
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

// Owned by the serial admission reporter. A failed POST is never retried here.
// Only the next report can use a different advertised application listener.
internal sealed class AdmissionPeerRoute(TimeProvider clock)
{
    private Uri? _failed;
    private long _failedAt;

    internal Uri? Resolve(PodInformation pod, SlimFaasOptions options, string ns)
    {
        var preferred = SlimFaasPeerEndpoint.Resolve(pod, options, ns, preferH2c: true);
        return preferred is not null && preferred == _failed && clock.GetElapsedTime(_failedAt) < TimeSpan.FromSeconds(30)
            ? SlimFaasPeerEndpoint.Resolve(pod, options, ns, exclude: preferred.Port)
            : preferred;
    }

    internal async Task<byte[]> PostAsync(HttpClient client, Uri endpoint, byte[] body, CancellationToken token)
    {
        try
        {
            return await AdmissionWorker.PostAsync(client, endpoint, body, token);
        }
        catch (Exception ex) when (ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError }
            or OperationCanceledException)
        {
            _failed = endpoint;
            _failedAt = clock.GetTimestamp();
            throw;
        }
    }
}
