using SlimFaas.Security;

namespace SlimFaas.Options;

/// <summary>
/// Extension methods for registering SlimFaas options
/// </summary>
public static class OptionsExtensions
{
    /// <summary>
    /// Adds and configures SlimFaas options from configuration
    /// </summary>
    public static IServiceCollection AddSlimFaasOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SlimFaasOptions>()
            .BindConfiguration(SlimFaasOptions.SectionName)
            .Validate(options => options.AsyncBodyOffloadThresholdBytes > 0 &&
                                 options.AsyncBodyOffloadThresholdBytes < Array.MaxLength,
                "SlimFaas:AsyncBodyOffloadThresholdBytes must fit the bounded request-body probe.")
            .Validate(options => options.AsyncAdmission.Valid,
                "SlimFaas:AsyncAdmission budgets must be nonnegative and ResumePercent must be between 1 and 99.")
            .Validate(options => options.AdaptiveOffload.Valid(options.AsyncBodyOffloadThresholdBytes),
                "AdaptiveOffload requires 0 <= LowBytes < HighBytes and a minimum body size from 64 KiB to the normal threshold.")
            .Validate<Microsoft.Extensions.Options.IOptions<SlimData.Options.ClusterFileOptions>>(
                (options, files) => !options.AdaptiveOffload.Enabled ||
                    files.Value is { RequiredDurableCopies: 2, DurableWrites: true },
                "AdaptiveOffload requires durable Files writes and two confirmed copies.")
            .Validate(ValidateStatusStreamOptions,
                "SlimFaas:StatusStream values are invalid.")
            .Validate(ValidateMetricsScrapingOptions,
                "SlimFaas:MetricsScraping values are invalid.")
            .Validate(ValidateKubernetesWatchOptions,
                "SlimFaas:KubernetesWatch values are invalid.")
            .Validate(ValidateTrustedProxies,
                "SlimFaas:TrustedProxies entries must be IP addresses or CIDR networks.")
            .ValidateOnStart();

        services.AddOptions<SlimDataOptions>()
            .BindConfiguration(SlimDataOptions.SectionName)
            .Validate(ValidateSlimDataOptions,
                "SlimData values are invalid.")
            .ValidateOnStart();

        services.AddOptions<WorkersOptions>()
            .BindConfiguration(WorkersOptions.SectionName)
            .ValidateOnStart();

        return services;
    }

    private static bool ValidateStatusStreamOptions(SlimFaasOptions options)
    {
        var s = options.StatusStream;
        return s.StateIntervalMilliseconds > 0
               && s.QueueLengthsCacheMilliseconds >= 0
               && s.JobsCacheMilliseconds >= 0
               && s.PeerSyncIntervalMilliseconds > 0
               && s.PeerSyncInitialDelayMilliseconds >= 0
               && s.MaxSseClients >= 0
               && s.SubscriberChannelCapacity > 0
               && s.RecentActivityLimit > 0
               && s.KnownIdsLimit > 0
               && s.MaxLiveEventsPerSecond >= 0
               && s.LiveEventSamplingRatio >= 0
               && s.LiveEventSamplingRatio <= 1
               && s.LiveActivityBatchSize > 0;
    }

    private static bool ValidateMetricsScrapingOptions(SlimFaasOptions options)
    {
        var metrics = options.MetricsScraping;
        return metrics.ScrapeIntervalMilliseconds > 0
               && metrics.MaxConcurrentTargets > 0
               && metrics.MaxResponseBytes > 0L
               && metrics.MaxLineBytes > 0
               && metrics.MaxLineBytes <= metrics.MaxResponseBytes
               && metrics.MaxSelectedSeriesPerTarget > 0
               && metrics.RequestTimeoutSeconds > 0;
    }

    private static bool ValidateKubernetesWatchOptions(SlimFaasOptions options)
    {
        var watch = options.KubernetesWatch;
        return watch.FunctionsResyncSeconds > 0
               && watch.JobsResyncSeconds > 0
               && watch.JobsConfigurationResyncSeconds > 0
               && watch.DebounceMilliseconds > 0
               // Doit rester sous le timeout du HttpClient du client k8s (~100 s).
               && watch.WatchTimeoutSeconds is > 0 and <= 90
               && watch.ReconnectInitialDelayMilliseconds > 0
               && watch.ReconnectMaxDelayMilliseconds >= watch.ReconnectInitialDelayMilliseconds;
    }

    private static bool ValidateTrustedProxies(SlimFaasOptions options)
        => TrustedProxies.TryParse(options.TrustedProxies, out _, out _, out _);

    private static bool ValidateSlimDataOptions(SlimDataOptions options)
        => options.WarmupRounds > 0
           && Enum.IsDefined(options.BatchMode)
           && options.BatchPartitionCount is >= 2 and <= 16
           && options.LowLoadRequestsPerSecond is >= 0.1d and <= 10_000d
           && options.QueueMutationMaxWaitMilliseconds is >= 0 and <= 225
           && (options.BatchMode != SlimDataBatchMode.PartitionedByKey ||
               (options.BatchPartitionCount & (options.BatchPartitionCount - 1)) == 0);

    /// <summary>
    /// Gets a temporary directory path for SlimData storage
    /// </summary>
    public static string GetTemporaryDirectory()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        if (File.Exists(tempDirectory))
        {
            return GetTemporaryDirectory();
        }

        Directory.CreateDirectory(tempDirectory);
        return tempDirectory;
    }
}
