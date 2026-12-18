using System.Text.Json.Serialization;
using ZLinq;

namespace SlimFaas.Kubernetes;

public record SlimFaasDeploymentInformation(int Replicas, IList<PodInformation> Pods);

public record DeploymentsInformations(
    IList<DeploymentInformation> Functions,
    SlimFaasDeploymentInformation SlimFaas,
    IEnumerable<PodInformation> Pods,
    Dictionary<string, bool>? LocalProcesses = null)
{
    // Complete inventory, including unready instances that could not be mapped to a routing endpoint.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal HashSet<string>? PresentReplicaIds { get; init; }
    [JsonIgnore]
    internal long ObservedAtTicks { get; init; } = DateTime.UtcNow.Ticks;

    internal DeploymentInformation? FindFunction(string functionName) => FindFunction(Functions, functionName);

    internal static DeploymentInformation? FindFunction(IEnumerable<DeploymentInformation> source, string functionName)
    {
        using var enumerator = source.AsValueEnumerable().Enumerator;
        if (enumerator.TryGetSpan(out var functions))
        {
            foreach (DeploymentInformation function in functions)
            {
                if (function.Deployment == functionName)
                    return function;
            }
        }
        else
        {
            while (enumerator.TryGetNext(out DeploymentInformation? function))
            {
                if (function.Deployment == functionName)
                    return function;
            }
        }
        return null;
    }
}

[JsonSerializable(typeof(DeploymentsInformations))]
[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public partial class DeploymentsInformationsSerializerContext : JsonSerializerContext;

public record ResourcesConfiguration(
    string? CpuRequest = null,
    string? CpuLimit = null,
    string? MemoryRequest = null,
    string? MemoryLimit = null);

public record DeploymentInformation(
    string Deployment,
    string Namespace,
    IList<PodInformation> Pods,
    SlimFaasConfiguration Configuration,
    int Replicas,
    int ReplicasAtStart = 1,
    int ReplicasMin = 0,
    int TimeoutSecondBeforeSetReplicasMin = 300,
    int NumberParallelRequest = 10,
    bool ReplicasStartAsSoonAsOneFunctionRetrieveARequest = false,
    PodType PodType = PodType.Deployment,
    IList<string>? DependsOn = null,
    ScheduleConfig? Schedule = null,
    IList<SubscribeEvent>? SubscribeEvents = null,
    FunctionVisibility Visibility = FunctionVisibility.Public,
    IList<PathVisibility>? PathsStartWithVisibility = null,
    string ResourceVersion = "",
    bool EndpointReady = false,
    FunctionTrust Trust = FunctionTrust.Trusted,
    ScaleConfig? Scale = null,
    int NumberParallelRequestPerPod = 10,
    ResourcesConfiguration? Resources = null,
    IList<SubscribeStream>? SubscribeStreams = null,
    int StreamMaxAgeSeconds = 86400,
    int StreamMaxLength = 100000,
    AdmissionPolicy? Admission = null
);

public record PodInformation(
    string Name,
    bool? Started,
    bool? Ready,
    string Ip,
    string DeploymentName,
    IList<int>? Ports = null,
    string ResourceVersion = "",
    string? ServiceName = null)
{
    public string? Lifecycle { get; init; }
    internal string? ObservedLifecycle => Lifecycle ?? (IsTerminating ? "Terminating" : null);
    public PodRequests? Requests { get; init; }
    public string? Uid { get; init; }
    public bool IsTerminating { get; init; }
    public IDictionary<string, string>? Annotations { get; init; }
    public string? RoutingKey { get; init; }
    public string? EndpointUrl { get; init; }
    public string? StartFailureReason { get; init; }
    public string? StartFailureMessage { get; init; }
    public string? AppFailureReason { get; init;}
    public string? AppFailureMessage { get; init; }
}
