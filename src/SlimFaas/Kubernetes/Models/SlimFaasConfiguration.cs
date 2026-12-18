using System.Text.Json.Serialization;

namespace SlimFaas.Kubernetes;

public record SlimFaasConfiguration
{
    public FunctionHttpTransport HttpTransport { get; init; } = FunctionHttpTransport.Default;
    public SlimFaasSyncConfiguration DefaultSync { get; init; } = new();
    public SlimFaasDefaultConfiguration DefaultAsync { get; init; } = new();
    public SlimFaasDefaultConfiguration DefaultPublish { get; init; } = new();
}

public record SlimFaasSyncConfiguration
{
    internal FunctionHttpTransport Transport { get; init; } = FunctionHttpTransport.Default;
    public int HttpTimeout { get; init; } = 120;
}

public record SlimFaasDefaultConfiguration
{
    internal SlimData.QueueDispatchDeadline? DispatchDeadline { get; init; }
    internal bool RequireDeliveryOutcome { get; init; }
    internal FunctionHttpTransport Transport { get; init; } = FunctionHttpTransport.Default;
    public int HttpTimeout { get; init; } = 120;
    public List<int> TimeoutRetries { get; init; } = [2, 4, 8];
    public List<int> HttpStatusRetries { get; init; } = [500, 502, 503, 504];
    public DeadLetterQueueConfiguration DeadLetterQueue { get; init; } = new();
}

public sealed record DeadLetterQueueConfiguration(
    bool Enabled = false,
    int MaxAgeSeconds = 604800,
    int MaxLength = 10000);

[JsonSerializable(typeof(SlimFaasConfiguration))]
[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public partial class SlimFaasConfigurationSerializerContext : JsonSerializerContext;
