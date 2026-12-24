using SlimFaas.RateLimiting;

namespace SlimFaas.Options;

/// <summary>
/// Configuration options for SlimFaas
/// </summary>
public class SlimFaasOptions
{
    public const string SectionName = "SlimFaas";

    /// <summary>
    /// Allow unsecure SSL connections
    /// </summary>
    public bool AllowUnsecureSsl { get; set; }

    /// <summary>
    /// Skip TLS verification of the Kubernetes API server certificate. Unsafe: the
    /// service-account token can be intercepted on the path to the API server.
    /// Logged as a warning at startup when enabled.
    /// </summary>
    public bool KubernetesSkipTlsVerify { get; set; }

    /// <summary>
    /// Reverse proxies allowed to set <c>X-Forwarded-For</c> (IP addresses or CIDR
    /// networks owned exclusively by the proxy, e.g. <c>10.0.0.5</c>). One hop is
    /// honoured. Empty (default): the header is ignored and callers are classified by
    /// their connection address. This controls authorization: never list the pod CIDR
    /// or any subnet where ordinary workloads run.
    /// </summary>
    public string[] TrustedProxies { get; set; } = [];

    /// <summary>Pair of declared HTTP container ports used for CNI-isolated function invocation.</summary>
    public int? PublicPort { get; set; }
    public int? PrivatePort { get; set; }

    public int[] H2cPorts { get; set; } = [];
    public int[] HttpsPorts { get; set; } = [];

    /// <summary>
    /// Jobs configuration in JSON format
    /// </summary>
    public string? JobsConfiguration { get; set; }

    /// <summary>
    /// CORS allowed origins (comma separated, or * for all)
    /// </summary>
    public string CorsAllowOrigin { get; set; } = "*";

    /// <summary>
    /// Base URL for SlimData service
    /// </summary>
    public string BaseSlimDataUrl { get; set; } = "http://{pod_name}.{service_name}.{namespace}.svc:3262";

    /// <summary>
    /// Base URL for function pods
    /// </summary>
    public string BaseFunctionUrl { get; set; } = "http://{pod_ip}:{pod_port}";

    /// <summary>
    /// Base URL for function pods (alternative)
    /// </summary>
    public string BaseFunctionPodUrl { get; set; } = "http://{pod_ip}:{pod_port}";

    /// <summary>
    /// Kubernetes namespace
    /// </summary>
    public string Namespace { get; set; } = "default";

    /// <summary>
    /// Orchestrator type: Kubernetes, Docker, or Local
    /// </summary>
    public string Orchestrator { get; set; } = "Kubernetes";

    /// <summary>
    /// Deterministic local topology used by integration tests and memory profiling.
    /// </summary>
    public LocalOrchestratorOptions Local { get; set; } = new();

    /// <summary>
    /// Connection to the native local process supervisor. This section is
    /// populated by <c>slimfaas local up</c> for child SlimFaas nodes.
    /// </summary>
    public ProcessOrchestratorOptions Process { get; set; } = new();

    /// <summary>
    /// Pod scaled up by default when infrastructure has never been called
    /// </summary>
    public bool PodScaledUpByDefaultWhenInfrastructureHasNeverCalled { get; set; }

    /// <summary>
    /// Rate limiting configuration
    /// </summary>
    public RateLimitingOptions RateLimiting { get; set; } = new();

    /// <summary>
    /// Port dédié aux connexions WebSocket des clients virtuels (jobs, etc.).
    /// 0 = désactivé.
    /// </summary>
    public int WebSocketPort { get; set; } = 5003;

    /// <summary>
    /// Shared secret that WebSocket clients must send as <c>Authorization: Bearer &lt;secret&gt;</c>
    /// when they open <c>/ws</c>. Empty (default) accepts every client that can reach the port.
    /// </summary>
    public string WebSocketSecret { get; set; } = "";

    /// <summary>
    /// Enables the SlimFaas dashboard/network front features.
    /// </summary>
    public bool EnableFront { get; set; } = true;

    /// <summary>
    /// Async request bodies strictly larger than this limit use Files instead of inline queue bytes.
    /// </summary>
    public long AsyncBodyOffloadThresholdBytes { get; set; } = 1024L * 1024L;

    public DeadLetterQueueOptions DeadLetterQueue { get; set; } = new();
    public StreamsOptions Streams { get; set; } = new();

    /// <summary>Allow dashboard visitors to view data keys, expiry and file sizes, without granting value access.</summary>
    public bool ExposeDataMetadata { get; set; }

    /// <summary>Allow dashboard visitors to read application logs from managed instances.</summary>
    public bool ExposeLogs { get; set; }

    /// <summary>
    /// Typed configuration for the dashboard status stream and live network activity events.
    /// </summary>
    public StatusStreamOptions StatusStream { get; set; } = new();

    /// <summary>
    /// Resource limits applied when scraping Prometheus endpoints.
    /// </summary>
    public MetricsScrapingOptions MetricsScraping { get; set; } = new();

    /// <summary>
    /// Watch-driven Kubernetes synchronization (Kubernetes orchestrator only).
    /// </summary>
    public KubernetesWatchOptions KubernetesWatch { get; set; } = new();
}

public sealed class DeadLetterQueueOptions
{
    public SlimFaas.Kubernetes.FunctionVisibility DefaultVisibility { get; set; } =
        SlimFaas.Kubernetes.FunctionVisibility.Private;
    public bool EnableFront { get; set; }
}

public sealed class StreamsOptions
{
    public SlimFaas.Kubernetes.FunctionVisibility DefaultVisibility { get; set; } =
        SlimFaas.Kubernetes.FunctionVisibility.Private;
    public bool EnableFront { get; set; }
}

public sealed class LocalOrchestratorOptions
{
    /// <summary>
    /// Number of SlimFaas nodes exposed by the local orchestrator.
    /// </summary>
    public int NodeCount { get; set; } = 3;

    /// <summary>
    /// Prefix used to build stable node names (for example slimfaas-0).
    /// </summary>
    public string NodeNamePrefix { get; set; } = "slimfaas-";

    /// <summary>
    /// First SlimData/Raft port. Each subsequent node uses the next port.
    /// </summary>
    public int SlimDataPortBase { get; set; } = 3262;

    /// <summary>
    /// First public SlimFaas HTTP port. Each subsequent node uses the next port.
    /// </summary>
    public int HttpPortBase { get; set; } = 30021;

    /// <summary>
    /// Function advertised to all local SlimFaas nodes.
    /// </summary>
    public string FunctionName { get; set; } = "memory-function";

    /// <summary>
    /// Host running the local test function.
    /// </summary>
    public string FunctionHost { get; set; } = "127.0.0.1";

    /// <summary>
    /// Port running the local test function.
    /// </summary>
    public int FunctionPort { get; set; } = 5050;

    /// <summary>
    /// Maximum number of concurrent asynchronous calls dispatched to the local function.
    /// </summary>
    public int NumberParallelRequest { get; set; } = 64;
}

public sealed class ProcessOrchestratorOptions
{
    public string SupervisorUrl { get; set; } = "";
    public string Token { get; set; } = "";
}

public class MetricsScrapingOptions
{
    /// <summary>
    /// Target interval between the start of two Prometheus scraping cycles.
    /// </summary>
    public int ScrapeIntervalMilliseconds { get; set; } = 2_000;

    /// <summary>
    /// Maximum number of metrics targets scraped concurrently by the leader.
    /// </summary>
    public int MaxConcurrentTargets { get; set; } = 8;

    /// <summary>
    /// Maximum number of bytes accepted from one metrics response.
    /// </summary>
    public long MaxResponseBytes { get; set; } = 8L * 1024L * 1024L;

    /// <summary>
    /// Maximum number of UTF-8 bytes accepted in one exposition line.
    /// </summary>
    public int MaxLineBytes { get; set; } = 64 * 1024;

    /// <summary>
    /// Maximum number of unique requested series retained from one target.
    /// </summary>
    public int MaxSelectedSeriesPerTarget { get; set; } = 10_000;

    /// <summary>
    /// Timeout in seconds for one HTTP request and its streamed body.
    /// </summary>
    public int RequestTimeoutSeconds { get; set; } = 10;
}

public class StatusStreamOptions
{
    /// <summary>
    /// Interval between periodic SSE state snapshots.
    /// </summary>
    public int StateIntervalMilliseconds { get; set; } = 1000;

    /// <summary>
    /// Cache duration for expensive queue length reads used by state snapshots.
    /// </summary>
    public int QueueLengthsCacheMilliseconds { get; set; } = 1000;

    /// <summary>
    /// Cache duration for job status snapshots used by state snapshots.
    /// </summary>
    public int JobsCacheMilliseconds { get; set; } = 1000;

    /// <summary>
    /// Interval between peer activity scrapes in multi-node deployments.
    /// </summary>
    public int PeerSyncIntervalMilliseconds { get; set; } = 500;

    /// <summary>
    /// Initial delay before the first peer activity scrape.
    /// </summary>
    public int PeerSyncInitialDelayMilliseconds { get; set; } = 500;

    /// <summary>
    /// Maximum concurrent SSE clients per SlimFaas pod. 0 means unlimited.
    /// </summary>
    public int MaxSseClients { get; set; }

    /// <summary>
    /// Bounded channel capacity per SSE subscriber for live activity events.
    /// </summary>
    public int SubscriberChannelCapacity { get; set; } = 10000;

    /// <summary>
    /// Maximum number of recent activity events retained in memory for snapshots and peer sync.
    /// </summary>
    public int RecentActivityLimit { get; set; } = 1000;

    /// <summary>
    /// Maximum number of event ids retained for peer de-duplication.
    /// </summary>
    public int KnownIdsLimit { get; set; } = 10000;

    /// <summary>
    /// Maximum live activity events broadcast per second per SlimFaas pod. 0 disables rate limiting.
    /// </summary>
    public int MaxLiveEventsPerSecond { get; set; }

    /// <summary>
    /// Live activity sampling ratio applied before broadcasting to SSE clients. 1.0 sends all events, 0 sends none.
    /// Stored events and peer synchronization are not sampled.
    /// </summary>
    public double LiveEventSamplingRatio { get; set; } = 1.0;

    /// <summary>
    /// Maximum number of live activity events grouped in a single SSE activity_batch frame.
    /// Batching lowers dashboard latency and browser overhead during bursts.
    /// </summary>
    public int LiveActivityBatchSize { get; set; } = 100;
}
