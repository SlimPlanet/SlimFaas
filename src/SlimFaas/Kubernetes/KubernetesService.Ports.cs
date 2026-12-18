using k8s.Models;

namespace SlimFaas.Kubernetes;

public partial class KubernetesService
{
    internal static IList<int> ResolveSlimFaasContainerPorts(
        IList<V1Container>? containers, PodInformation pod, string? baseSlimDataUrl = null, string? kubeNamespace = null)
        => RuntimePorts(ResolveRuntimeContainer(containers, pod, baseSlimDataUrl, kubeNamespace));

    private static int[] RuntimePorts(V1Container? runtime) =>
        runtime?.Ports?.Where(IsTcpPort).Select(port => port.ContainerPort).Distinct().ToArray() ?? [];

    private static V1Container? ResolveRuntimeContainer(
        IList<V1Container>? containers, PodInformation pod, string? baseSlimDataUrl, string? kubeNamespace)
    {
        // A fixed endpoint needs no declared ports. Membership still needs Started.
        if (containers is { Count: 1 }) return containers[0];
        V1Container[] declared = containers?.Where(container => container.Ports?.Any(IsTcpPort) == true).ToArray() ?? [];
        if (declared.Length == 0)
            return null;
        if (declared.Length == 1)
            return declared[0];

        string endpoint = SlimDataEndpoint.Get(pod, baseSlimDataUrl, kubeNamespace);
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? raft))
            throw new InvalidOperationException($"Unable to resolve the SlimData endpoint for pod '{pod.Name}'.");
        V1Container[] owners = declared.Where(container => container.Ports.Any(port =>
            IsTcpPort(port) && port.ContainerPort == raft.Port)).ToArray();
        if (owners.Length != 1)
            throw new InvalidOperationException(
                $"Pod '{pod.Name}' must declare Raft TCP port {raft.Port} on exactly one container to distinguish SlimFaas listeners from sidecars.");
        return owners[0];
    }

    private static bool IsTcpPort(V1ContainerPort port) => port.ContainerPort > 0 &&
        (string.IsNullOrEmpty(port.Protocol) || string.Equals(port.Protocol, "TCP", StringComparison.OrdinalIgnoreCase));
}
