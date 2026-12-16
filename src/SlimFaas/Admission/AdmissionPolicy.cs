using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SlimFaas.Kubernetes;

[JsonConverter(typeof(JsonStringEnumConverter<AdmissionMode>))]
public enum AdmissionMode { Default, Local, Strict, StrictBatched }

public sealed record AdmissionIntervals(int Idle = 5000, int Active = 1000, int Pressure = 250);
public sealed record AdmissionRule(string Query, double StopAt, double ResumeAt);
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

    internal bool Strict => Sync.Mode is AdmissionMode.Strict or AdmissionMode.StrictBatched;
    internal bool SelectPod => Sync.Mode != AdmissionMode.Default || Async.UseMetrics;
    internal bool Collect => SelectPod && (Shared.MaxConcurrencyQuery is not null || Shared.Rules.Length > 0);
    internal bool UsesCapacity(bool asyncPath) => Shared.MaxConcurrencyQuery is not null &&
        (asyncPath ? Strict || Async.UseMetrics : Sync.Mode != AdmissionMode.Default);
    internal bool UsesRules(bool asyncPath) => Shared.Rules.Length > 0 &&
        (asyncPath ? Async.UseMetrics : Sync.Mode != AdmissionMode.Default);

    internal AdmissionPolicy Validate()
    {
        if (Sync is null || Async is null || Shared?.Rules is null || Shared.ScrapeMs is not { } intervals ||
            !Enum.IsDefined(Sync.Mode) || Sync.MaxPendingPerGateway < 0 ||
            Sync.MaxWaitSeconds is <= 0 or > 86400 || intervals.Pressure < 50 ||
            intervals.Pressure > intervals.Active || intervals.Active > intervals.Idle || intervals.Idle > 300000)
            throw new FormatException("Invalid SlimFaas/Admission mode, wait limits or scrape intervals.");
        if (Shared.MaxConcurrencyQuery is { } query) ValidateQuery(query);
        foreach (var rule in Shared.Rules)
        {
            if (rule is null || !double.IsFinite(rule.StopAt) || !double.IsFinite(rule.ResumeAt) ||
                rule.ResumeAt >= rule.StopAt)
                throw new FormatException("SlimFaas/Admission rules require ResumeAt < StopAt.");
            ValidateQuery(rule.Query);
        }
        return this;
    }

    private static void ValidateQuery(string query)
    {
        bool quoted = false;
        foreach (var c in query ?? string.Empty)
        {
            if (c == '"') quoted = !quoted;
            if (!quoted && c == '[')
                throw new FormatException("SlimFaas/Admission supports instant queries only.");
        }
        if (string.IsNullOrWhiteSpace(query) || PromQlQueryCompiler.Compile(query).ReferencedMetricNames.Count == 0)
            throw new FormatException("SlimFaas/Admission requires a per-pod PromQL metric.");
    }
}

[JsonSerializable(typeof(AdmissionPolicy))]
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
internal partial class AdmissionPolicyJson : JsonSerializerContext;
