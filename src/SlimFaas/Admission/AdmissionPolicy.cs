using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SlimFaas.Kubernetes;

[JsonConverter(typeof(JsonStringEnumConverter<AdmissionMode>))]
public enum AdmissionMode { Default, Local, Strict }

public sealed record AdmissionIntervals(int Idle = 5000, int Active = 1000, int Pressure = 250);
public sealed record AdmissionRule(string Query, double StopAt, double ResumeAt)
{
    // Resolved before publication so a reference and its inline query share the same policy version.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScaleMetric { get; init; }
}
public sealed record SharedAdmission
{
    // Equivalent policies on different gateways must produce the same identity.
    // Key by instance so a record copy with changed rules never inherits a cached stamp.
    private static readonly ConditionalWeakTable<SharedAdmission, string> Versions = new();
    internal string Version => Versions.GetValue(this, static policy => Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(policy, AdmissionPolicyJson.Default.SharedAdmission))));

    public string? MaxConcurrencyQuery { get; init; }
    public AdmissionRule[] Rules { get; init; } = [];
    public AdmissionIntervals ScrapeMs { get; init; } = new();
}

public sealed record SyncAdmission(AdmissionMode Mode = AdmissionMode.Default,
    int MaxPendingPerGateway = 128, int? MaxWaitSeconds = null);
public sealed record AsyncAdmission(bool UseMetrics = false);

public sealed record AdmissionPolicy
{
    public SharedAdmission Shared { get; init; } = new();
    public SyncAdmission Sync { get; init; } = new();
    public AsyncAdmission Async { get; init; } = new();

    internal bool Strict => Sync.Mode == AdmissionMode.Strict;
    internal bool SelectPod => Sync.Mode != AdmissionMode.Default || Async.UseMetrics;
    internal bool Collect => SelectPod && (Shared.MaxConcurrencyQuery is not null || Shared.Rules.Length > 0);
    internal bool UsesCapacity(bool asyncPath) => Shared.MaxConcurrencyQuery is not null &&
        (asyncPath ? Strict || Async.UseMetrics : Sync.Mode != AdmissionMode.Default);
    internal bool UsesRules(bool asyncPath) => Shared.Rules.Length > 0 &&
        (asyncPath ? Async.UseMetrics : Sync.Mode != AdmissionMode.Default);

    internal AdmissionPolicy Validate(ScaleConfig? scale = null)
    {
        if (Sync is null || Async is null || Shared?.Rules is null || Shared.ScrapeMs is not { } intervals ||
            !Enum.IsDefined(Sync.Mode) || Sync.MaxPendingPerGateway < 0 ||
            Sync.MaxWaitSeconds is <= 0 or > 86400 || intervals.Pressure < 50 ||
            intervals.Pressure > intervals.Active || intervals.Active > intervals.Idle || intervals.Idle > 300000)
            throw new FormatException("Invalid SlimFaas/Admission mode, wait limits or scrape intervals.");
        if (Shared.MaxConcurrencyQuery is { } query) ValidateQuery(query);
        AdmissionRule[]? resolved = null;
        for (int i = 0; i < Shared.Rules.Length; i++)
        {
            var rule = Shared.Rules[i];
            if (rule is null || !double.IsFinite(rule.StopAt) || !double.IsFinite(rule.ResumeAt) ||
                rule.ResumeAt >= rule.StopAt)
                throw new FormatException("SlimFaas/Admission rules require ResumeAt < StopAt.");
            if (rule.ScaleMetric is { } name)
            {
                if (rule.Query is not null || string.IsNullOrWhiteSpace(name))
                    throw new FormatException("Specify either Query or a non-empty ScaleMetric in each SlimFaas/Admission rule.");
                resolved ??= [.. Shared.Rules];
                resolved[i] = rule = new AdmissionRule(ResolveQuery(scale, name), rule.StopAt, rule.ResumeAt);
            }
            ValidateQuery(rule.Query);
        }
        return resolved is null ? this : this with { Shared = Shared with { Rules = resolved } };
    }

    private static string ResolveQuery(ScaleConfig? scale, string name)
    {
        ScaleTrigger? match = null;
        foreach (var trigger in scale?.Triggers ?? [])
        {
            if (trigger?.MetricName != name) continue;
            if (match is not null)
                throw new FormatException($"SlimFaas/Admission ScaleMetric '{name}' matches multiple triggers.");
            match = trigger;
        }
        if (match is not { Source: null })
            throw new FormatException($"SlimFaas/Admission ScaleMetric '{name}' requires a local SlimFaas/Scale trigger.");
        return match.Query;
    }

    private static void ValidateQuery(string query)
    {
        var compiled = string.IsNullOrWhiteSpace(query) ? null : PromQlQueryCompiler.Compile(query);
        if (compiled?.HasRangeSelector == true)
            throw new FormatException("SlimFaas/Admission supports instant queries only.");
        if (compiled is null || compiled.ReferencedMetricNames.Count == 0)
            throw new FormatException("SlimFaas/Admission requires a per-pod PromQL metric.");
    }
}

[JsonSerializable(typeof(AdmissionPolicy))]
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
internal partial class AdmissionPolicyJson : JsonSerializerContext;
