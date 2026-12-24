using System.Diagnostics;
using System.Security.Cryptography;
using MemoryPack;
using Microsoft.Extensions.Options;
using SlimFaas.Database;
using SlimFaas.Kubernetes;
using SlimFaas.Options;
using ZLinq;

namespace SlimFaas.Workers;

public class MetricsScrapingWorker(
    IReplicasService replicasService,
    IMasterService masterService,
    IHttpClientFactory httpClientFactory,
    IMetricsStore metricsStore,
    IDatabaseService databaseService,
    ISlimDataStatus slimDataStatus,
    IMetricsScrapingGuard scrapingGuard,
    IRequestedMetricsRegistry requestedMetricsRegistry,
    ILogger<MetricsScrapingWorker> logger,
    IOptions<SlimFaasOptions> slimFaasOptions,
    int delay = 0,
    ExternalMetricsSourceStore? externalSources = null,
    FunctionProtocolDiscovery? protocols = null,
    AdmissionState? admission = null,
    DotNext.Net.Cluster.Consensus.Raft.IRaftCluster? cluster = null,
    SlimData.SlimDataQueueSignal? queues = null)
    : BackgroundService
{
    private readonly ExternalMetricsSourceStore _externalSources = externalSources ?? new();

    private const string MetricsStoreKey = "metrics:store";
    private const string MetricsStoreVersionKey = "metrics:store:version";
    private const long ThirtyMinutesInMilliseconds = 1_800_000;
    private static readonly TimeSpan PersistenceInterval = TimeSpan.FromSeconds(30);

    private readonly MetricsScrapingOptions _metricsScrapingOptions = slimFaasOptions.Value.MetricsScraping;
    private readonly bool _hasDelayOverride = delay > 0;
    private readonly int _scrapeIntervalMilliseconds = delay > 0
        ? delay
        : slimFaasOptions.Value.MetricsScraping.ScrapeIntervalMilliseconds;
    private readonly Dictionary<string, long> _nextScrapeByDeployment = new(StringComparer.Ordinal);
    private DateTimeOffset _nextPersistenceUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _nextLegacyHydrationUtc = DateTimeOffset.MinValue;
    private byte[]? _lastHydratedVersion;
    private byte[]? _lastLegacyPayloadHash;
    private bool _wasMaster;
    private sealed record Generation(long Term, bool Adaptive, bool Leader);
    private volatile Generation? _generation;
    private CancellationTokenSource? _requests;

    public override void Dispose()
    {
        base.Dispose();
        _requests?.Dispose();
        GC.SuppressFinalize(this);
    }

    private void RefreshGeneration(bool adaptive, CancellationToken stoppingToken)
    {
        long term = cluster?.AuditTrail.Term ?? 0;
        bool leader = masterService.IsMaster;
        if (_generation is { } current && current.Term == term && current.Adaptive == adaptive && current.Leader == leader)
            return;
        _generation = new(term, adaptive, leader);
        _requests?.Cancel();
        _requests?.Dispose();
        _requests = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _running.Clear();
        _adaptive.Clear();
        _historyDue.Clear();
        _nextScrapeByDeployment.Clear();
        _externalSources.Reset();
        _wasMaster = false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var cycleStartedTimestamp = Stopwatch.GetTimestamp();
            try
            {
                await slimDataStatus.WaitForReadyAsync();

                var deployments = replicasService.Deployments;
                var loopIntervalMilliseconds = ResolveLoopIntervalMilliseconds(deployments);

                // 👉 Est-ce qu'au moins une fonction utilise le ScaleConfig ?
                var scaledDeployments = deployments.Functions.AsValueEnumerable()
                    .Where(static f => f.Scale is { Triggers.Count: > 0 })
                    .Select(static f => f.Deployment)
                    .ToHashSet(StringComparer.Ordinal);

                var hasScaleConfig = scaledDeployments.Count > 0;

                // 👉 Si aucune fonction n'a Scale ET aucune requête PromQL n'a été faite, on ne scrape pas
                bool adaptive = admission is not null && deployments.Functions.Any(f => f.Admission?.Collect == true);
                RefreshGeneration(adaptive, stoppingToken);
                if (!hasScaleConfig && !scrapingGuard.IsEnabled && !adaptive)
                {
                    _externalSources.Retain(new HashSet<string>(StringComparer.Ordinal));
                    ExternalScalerTelemetry.RetainTriggers(deployments.Functions);
                    await DelayUntilNextScrapeCycleAsync(
                        cycleStartedTimestamp,
                        loopIntervalMilliseconds,
                        stoppingToken);
                    continue;
                }

                if (!masterService.IsMaster)
                {
                    _wasMaster = false;
                    _externalSources.Reset();
                    await TryHydrateMetricsFromDatabaseAsync(stoppingToken);
                    await Task.Delay(1000, stoppingToken);
                    continue;
                }

                if (!_wasMaster)
                {
                    _externalSources.Reset();
                    _nextScrapeByDeployment.Clear();
                    // Restore the latest persisted history before the first scrape
                    // after startup or a leadership change. This keeps range queries
                    // immediately usable without putting persistence on the hot path.
                    await TryHydrateMetricsFromDatabaseAsync(stoppingToken);
                    _wasMaster = true;
                }

                if (!masterService.IsMaster)
                {
                    _wasMaster = false;
                    continue;
                }

                var targetsByDeployment = deployments.GetMetricsTargets();
                var externalTargets = new Dictionary<string, ExternalMetricsSource>(StringComparer.Ordinal);
                foreach (var function in deployments.Functions)
                {
                    if (function.Scale is not { } scale) continue;
                    foreach (var name in scale.Triggers.AsValueEnumerable().Select(static t => t.Source)
                                 .Where(static n => n is not null).Distinct())
                    {
                        var source = ExternalMetricsSource.Resolve(function.Namespace, function.Deployment, scale, name!);
                        if (source is null) continue;
                        externalTargets[source.Identity] = source;
                        targetsByDeployment[source.Identity] = new List<string> { source.Url };
                    }
                }
                _externalSources.Retain(externalTargets.Keys.ToHashSet(StringComparer.Ordinal));
                ExternalScalerTelemetry.RetainTriggers(deployments.Functions);

                // Si aucune cible annotée prometheus n'existe, on ne fait rien
                if (targetsByDeployment.Count == 0)
                {
                    foreach (var target in _adaptive.Values) target.Retire();
                    _adaptive.Clear();
                    await DelayUntilNextScrapeCycleAsync(
                        cycleStartedTimestamp,
                        loopIntervalMilliseconds,
                        stoppingToken);
                    continue;
                }

                var requestedMetricNames = requestedMetricsRegistry.GetRequestedMetricNames();
                if (requestedMetricNames.Count == 0)
                {
                    await DelayUntilNextScrapeCycleAsync(
                        cycleStartedTimestamp,
                        loopIntervalMilliseconds,
                        stoppingToken);
                    continue;
                }

                var dueTargets = SelectDueTargets(deployments, targetsByDeployment, externalTargets);
                if (adaptive)
                {
                    if (!scrapingGuard.IsEnabled)
                    {
                        if (MetricsWorker.NeedsQueueMetrics(requestedMetricNames)) scaledDeployments.Add("slimfaas");
                        dueTargets.RemoveAll(x => !scaledDeployments.Contains(x.Deployment) && !externalTargets.ContainsKey(x.Deployment));
                    }
                    ScheduleAdaptive(deployments, targetsByDeployment, dueTargets, externalTargets, requestedMetricNames, _requests!.Token);
                }
                else if (dueTargets.Count > 0)
                {
                    var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    using var concurrency = new SemaphoreSlim(_metricsScrapingOptions.MaxConcurrentTargets);
                    foreach (var group in dueTargets.GroupBy(t => t.Url, StringComparer.Ordinal))
                    {
                        var consumers = group.Select(t => new Consumer(t.Deployment, null,
                            externalTargets.GetValueOrDefault(t.Deployment), true)).ToArray();
                        _running[group.Key] = ScrapeTargetBoundedAsync(group.Key, ts, requestedMetricNames,
                            consumers, concurrency, _requests!.Token);
                    }
                    await Task.WhenAll(_running.Values);
                    _running.Clear();
                }
                await PersistMetricsSnapshotIfDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                logger.LogGlobalErrorInMetricsScrapingWorker(e);
            }

            try
            {
                var deployments = replicasService.Deployments;
                await DelayUntilNextScrapeCycleAsync(
                    cycleStartedTimestamp,
                    ResolveLoopIntervalMilliseconds(deployments),
                    stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Expected when stoppingToken is cancelled; ignore.
            }
            catch (Exception e)
            {
                logger.LogUnexpectedErrorDuringDelayInMetricsScrapingWorker(e);
            }
        }
    }

    private static string? GetTargetIdentityFromUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u))
        {
            // Kubernetes targets have one IP per pod, so keeping the historic
            // host-only identity preserves persisted series during upgrades.
            // The local runner exposes every replica on the loopback address
            // with a distinct port; include that port to avoid merging pods.
            return u.IsLoopback ? u.Authority : u.Host;
        }
        return null;
    }

    private static async Task DelayUntilNextScrapeCycleAsync(
        long cycleStartedTimestamp,
        int intervalMilliseconds,
        CancellationToken stoppingToken)
    {
        var elapsed = Stopwatch.GetElapsedTime(cycleStartedTimestamp);
        var remaining = TimeSpan.FromMilliseconds(intervalMilliseconds) - elapsed;
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining, stoppingToken);
    }

    private int ResolveLoopIntervalMilliseconds(DeploymentsInformations deployments)
    {
        if (admission is not null && deployments.Functions.Any(f => f.Admission?.Collect == true))
            return 25;
        if (_hasDelayOverride)
            return _scrapeIntervalMilliseconds;

        var minimum = _scrapeIntervalMilliseconds;
        foreach (var function in deployments.Functions)
        {
            if (function.Scale is { Triggers.Count: > 0, ScrapeIntervalMilliseconds: { } configured })
                minimum = Math.Min(minimum, configured);
        }

        return minimum;
    }

    private List<(string Deployment, string Url)> SelectDueTargets(
        DeploymentsInformations deployments,
        IDictionary<string, IList<string>> targetsByDeployment,
        IReadOnlyDictionary<string, ExternalMetricsSource> externalTargets)
    {
        var functions = deployments.Functions.AsValueEnumerable().ToDictionary(
            static function => function.Deployment,
            StringComparer.Ordinal);
        var currentDeployments = targetsByDeployment.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var staleDeployment in _nextScrapeByDeployment.Keys.AsValueEnumerable()
                     .Where(key => !currentDeployments.Contains(key))
                     .ToArray())
        {
            _nextScrapeByDeployment.Remove(staleDeployment);
        }

        var now = Stopwatch.GetTimestamp();
        var dueTargets = new List<(string Deployment, string Url)>();
        foreach (var (deployment, urls) in targetsByDeployment)
        {
            if (_nextScrapeByDeployment.TryGetValue(deployment, out var nextScrape) && now < nextScrape)
                continue;

            var intervalMilliseconds = _scrapeIntervalMilliseconds;
            if (!_hasDelayOverride &&
                functions.TryGetValue(externalTargets.GetValueOrDefault(deployment)?.Function ?? deployment, out var function) &&
                function.Scale?.ScrapeIntervalMilliseconds is { } configured)
            {
                intervalMilliseconds = configured;
            }

            _nextScrapeByDeployment[deployment] = now +
                (long)(intervalMilliseconds / 1_000.0 * Stopwatch.Frequency);
            foreach (string url in urls.AsValueEnumerable())
                dueTargets.Add((deployment, url));

            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogScrapingMetricsForDeploymentWithTargets(deployment, urls.Count);
            }
        }

        return dueTargets;
    }

    private sealed class AdaptiveTarget(string uid, long term, SharedAdmission policy)
    {
        internal readonly string Uid = uid;
        internal readonly long Term = term;
        internal readonly SharedAdmission Policy = policy;
        internal readonly PodEvaluator Evaluator = new(policy);
        internal int IntervalMs = policy.ScrapeMs.Idle;
        internal ScrapeReason Reason;
        internal long Due;
        internal int Failures;
        internal bool Success;
        internal readonly Lock Publication = new();
        internal volatile bool Retired;
        internal void Retire()
        {
            lock (Publication) Retired = true;
        }
    }

    private sealed record Consumer(string Name, AdaptiveTarget? Target, ExternalMetricsSource? Source, bool History);
    private readonly Dictionary<(string Deployment, string Url), AdaptiveTarget> _adaptive = [];
    private readonly Dictionary<string, Task> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Deployment, string Url), long> _historyDue = [];

    internal static int Interval(AdmissionIntervals times, HttpDemand demand, PodSample? sample, int podRunning = 0) =>
        Interval(times, demand, sample, podRunning, out _);

    internal static int Interval(AdmissionIntervals times, HttpDemand demand, PodSample? sample, int podRunning,
        out ScrapeReason reason)
    {
        reason = demand.Waiting > 0 ? ScrapeReason.Waiting :
            sample?.Pressure == true ? ScrapeReason.Metrics :
            sample?.Capacity is { } limit && podRunning >= limit ? ScrapeReason.Busy :
            demand.Total != 0 ? ScrapeReason.Executing : ScrapeReason.Idle;
        return reason switch
        {
            ScrapeReason.Idle => times.Idle,
            ScrapeReason.Executing => times.Active,
            _ => times.Pressure
        };
    }

    private void ScheduleAdaptive(DeploymentsInformations deployments, IDictionary<string, IList<string>> targets,
        List<(string Deployment, string Url)> due,
        Dictionary<string, ExternalMetricsSource> external, IReadOnlyCollection<string> names,
        CancellationToken token)
    {
        long now = admission!.Now;
        long term = cluster?.AuditTrail.Term ?? 0;
        foreach (var url in _running.Where(x => x.Value.IsCompleted).Select(x => x.Key).ToArray())
            _running.Remove(url);
        foreach (var target in due) _historyDue.TryAdd(target, now);
        var candidates = new List<(string Name, string Url, AdaptiveTarget? Target, long Due)>();
        var live = new HashSet<(string Deployment, string Url)>();
        var peers = admission.CapturePeers();
        foreach (var function in deployments.Functions)
        {
            if (function.Admission is not { Collect: true } config || function.Replicas == 0) continue;
            var demand = admission.Demand(function.Deployment, peers);
            foreach (var pod in function.Pods)
            {
                if (pod.Ready != true || pod.IsTerminating) continue;
                foreach (string url in pod.GetMetricsTargets())
                {
                    var identity = (function.Deployment, url);
                    if (!live.Add(identity)) continue;
                    string uid = AdmissionState.Identity(pod);
                    if (!_adaptive.TryGetValue(identity, out var item) || item.Uid != uid || item.Term != term ||
                        item.Policy.MaxConcurrencyQuery != config.Shared.MaxConcurrencyQuery ||
                        item.Policy.ScrapeMs != config.Shared.ScrapeMs || !item.Policy.Rules.SequenceEqual(config.Shared.Rules))
                    {
                        item?.Retire();
                        _adaptive[identity] = item = new(uid, term, config.Shared);
                    }
                    if (_running.ContainsKey(url)) continue;
                    int interval = Interval(config.Shared.ScrapeMs, demand, admission.Sample(function.Deployment, uid),
                        admission.Load(function.Deployment).RunningOn(uid), out item.Reason);
                    if (interval < item.IntervalMs && item.Failures == 0) item.Due = now;
                    item.IntervalMs = interval;
                    long deadline = Math.Min(item.Due, _historyDue.GetValueOrDefault((function.Deployment, url), long.MaxValue));
                    if (deadline <= now) candidates.Add((function.Deployment, url, item, deadline));
                }
            }
        }
        foreach (var key in _adaptive.Keys.Where(key => !live.Contains(key)).ToArray())
            if (_adaptive.Remove(key, out var retired)) retired.Retire();
        foreach (var (pair, deadline) in _historyDue.ToArray())
        {
            if (live.Contains(pair)) continue;
            if (deployments.FindFunction(pair.Deployment)?.Admission?.Collect == true ||
                !targets.TryGetValue(pair.Deployment, out var urls) || !urls.Contains(pair.Url))
                _historyDue.Remove(pair);
            else candidates.Add((pair.Deployment, pair.Url, null, deadline));
        }
        foreach (var group in candidates.OrderBy(c => c.Due).GroupBy(c => c.Url, StringComparer.Ordinal))
        {
            if (_running.Count >= _metricsScrapingOptions.MaxConcurrentTargets) break;
            if (_running.ContainsKey(group.Key)) continue;
            var consumers = group.Select(c => new Consumer(c.Name, c.Target, external.GetValueOrDefault(c.Name),
                _historyDue.Remove((c.Name, c.Url)))).ToArray();
            _running[group.Key] = RunAsync(group.Key, consumers);
        }

        async Task RunAsync(string url, Consumer[] consumers)
        {
            foreach (var c in consumers)
                if (c.Target is { } target) target.Success = false;
            await ScrapeTargetAsync(url, now / 1000, names, consumers, token);
            foreach (var c in consumers)
            {
                if (c.Target is not { } target) continue;
                target.Failures = target.Success ? 0 : Math.Min(5, target.Failures + 1);
                int interval = target.IntervalMs;
                int delayMs = target.Success ? interval : Math.Min(target.Policy.ScrapeMs.Idle, interval << target.Failures);
                target.Due = admission.Now + delayMs - Random.Shared.Next(delayMs / 10 + 1);
            }
        }
    }

    private async Task ScrapeTargetBoundedAsync(
        string url,
        long timestamp,
        IReadOnlyCollection<string> requestedMetricNames,
        Consumer[] consumers,
        SemaphoreSlim concurrency,
        CancellationToken stoppingToken)
    {
        await concurrency.WaitAsync(stoppingToken);
        try
        {
            await ScrapeTargetAsync(url, timestamp, requestedMetricNames, consumers, stoppingToken);
        }
        finally
        {
            concurrency.Release();
        }
    }

    // A dedicated management port may serve HTTP/1.1 even when invocations use h2c.
    internal static async Task ApplyFunctionProtocolAsync(HttpRequestMessage request, DeploymentInformation? function,
        FunctionProtocolDiscovery protocols, CancellationToken token)
    {
        Uri uri = request.RequestUri!;
        if (function is null || function.PodType == PodType.WebSocket || uri.Scheme != Uri.UriSchemeHttp ||
            function.Configuration.HttpTransport is not { UseTls: false, Protocol: var protocol } ||
            protocol is not (FunctionHttpProtocol.Auto or FunctionHttpProtocol.H2c) ||
            !function.Pods.Any(p => p.Ready == true && p.Ip == uri.Host && p.Ports is { Count: > 0 } && p.Ports[0] == uri.Port))
            return;

        if (protocol == FunctionHttpProtocol.H2c ||
            (await protocols.Resolve(function.Deployment, uri).WaitAsync(token)).Http2 == true)
        {
            request.Version = System.Net.HttpVersion.Version20;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }
    }

    private HashSet<string> HistoryNames(Consumer consumer, IReadOnlyCollection<string> registered)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (scrapingGuard.IsEnabled && requestedMetricsRegistry is RequestedMetricsRegistry registry)
            names.UnionWith(registry.DebugMetrics(consumer.Source?.Identity));
        var function = replicasService.Deployments.FindFunction(consumer.Source?.Function ?? consumer.Name);
        if (consumer.Source is null && consumer.Name == "slimfaas")
            names.UnionWith(MetricsWorker.RequestedQueueMetrics(registered));
        // Custom registries without per-source debug information expose only the global selection.
        if (consumer is { Target: null, Source: null } && scrapingGuard.IsEnabled &&
            requestedMetricsRegistry is not RequestedMetricsRegistry && function?.Scale is not { Triggers.Count: > 0 })
            names.UnionWith(registered);
        if (function?.Scale is not { } config) return names;
        foreach (var trigger in config.Triggers)
        {
            if (trigger.Source != consumer.Source?.Name || string.IsNullOrWhiteSpace(trigger.Query)) continue;
            try { names.UnionWith(PromQlQueryCompiler.Compile(trigger.Query).ReferencedMetricNames); }
            catch (FormatException) { /* The scaler reports invalid queries. */ }
        }
        return names;
    }

    private static Dictionary<string, double> SelectHistory(IReadOnlyDictionary<string, double> metrics,
        HashSet<string> families)
    {
        Dictionary<string, double> values = new(StringComparer.Ordinal);
        foreach (var (key, value) in metrics)
        {
            int brace = key.IndexOf('{', StringComparison.Ordinal);
            if (families.Contains(brace < 0 ? key : key[..brace])) values.Add(key, value);
        }
        return values;
    }

    private TimeSpan TimeoutFor(Consumer consumer)
    {
        var limit = TimeSpan.FromSeconds(_metricsScrapingOptions.RequestTimeoutSeconds);
        return consumer.Target is { } target
            ? TimeSpan.FromMilliseconds(Math.Min(limit.TotalMilliseconds, Math.Clamp(target.IntervalMs, 200, 1500)))
            : limit;
    }

    private async Task ScrapeTargetAsync(string url, long timestamp, IReadOnlyCollection<string> requestedMetricNames,
        Consumer[] consumers, CancellationToken stoppingToken)
    {
        var generation = _generation!;
        bool IsCurrent() => ReferenceEquals(_generation, generation) && !stoppingToken.IsCancellationRequested &&
            masterService.IsMaster && generation.Leader && generation.Term == (cluster?.AuditTrail.Term ?? 0);
        void RecordFailure(string reason, ScalerState state)
        {
            if (!IsCurrent()) return;
            foreach (var c in consumers)
            {
                if (c.Source is null) MetricsScrapingTelemetry.RecordFailure(c.Name, reason);
                else _externalSources.Record(c.Source, state, timestamp);
            }
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            var targetIdentity = GetTargetIdentityFromUrl(url);
            if (string.IsNullOrEmpty(targetIdentity))
            {
                RecordFailure("invalid_url", ScalerState.Misconfigured);
                return;
            }

            var http = httpClientFactory.CreateClient(nameof(MetricsScrapingWorker));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var scrapeTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            // A shared read may outlive individual admission deadlines.
            var historyTimeout = TimeSpan.FromSeconds(_metricsScrapingOptions.RequestTimeoutSeconds);
            scrapeTimeout.CancelAfter(consumers.Any(c => c.History) ? historyTimeout : consumers.Max(TimeoutFor));
            var histories = new Dictionary<Consumer, HashSet<string>>();
            var selection = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in consumers)
            {
                if (c.Target is { } target) selection.UnionWith(target.Evaluator.MetricNames);
                if (c.History) selection.UnionWith(histories[c] = HistoryNames(c, requestedMetricNames));
            }
            if (protocols is not null && consumers.FirstOrDefault(c => c.Source is null) is { } local)
                await ApplyFunctionProtocolAsync(req, replicasService.Deployments.FindFunction(local.Name), protocols, scrapeTimeout.Token);
            using var resp = await http.SendAsync(
                req,
                HttpCompletionOption.ResponseHeadersRead,
                scrapeTimeout.Token);
            if (!resp.IsSuccessStatusCode)
            {
                RecordFailure("http_status", ScalerState.Unavailable);
                return;
            }

            var contentLength = resp.Content.Headers.ContentLength;
            if (contentLength > _metricsScrapingOptions.MaxResponseBytes)
            {
                logger.LogMetricsScrapeRejectedForContentLength(url, contentLength, _metricsScrapingOptions.MaxResponseBytes);
                RecordFailure("response_too_large", ScalerState.InvalidMetric);
                return;
            }

            await using var body = await resp.Content
                .ReadAsStreamAsync(scrapeTimeout.Token)
                .ConfigureAwait(false);
            bool adaptive = consumers.Any(c => c.Target is not null);
            var invalid = adaptive || consumers.Any(c => c.Source is not null) ? new HashSet<string>(StringComparer.Ordinal) : null;
            var parsed = await PrometheusStreamParser.ParseAsync(body, selection,
                _metricsScrapingOptions, scrapeTimeout.Token, invalidMetrics: invalid);
            scrapeTimeout.Token.ThrowIfCancellationRequested();
            if (!IsCurrent()) return;
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (adaptive) AdmissionTelemetry.Bytes.Add(parsed.BytesRead);
            foreach (var c in consumers)
            {
                if (c.Target is not { } target || !masterService.IsMaster || target.Term != (cluster?.AuditTrail.Term ?? 0)) continue;
                if (elapsed >= TimeoutFor(c))
                {
                    MetricsScrapingTelemetry.RecordFailure(c.Name, "timeout");
                    continue;
                }
                var sample = target.Evaluator.Evaluate(c.Name, target.Uid, target.Term, 0,
                    admission!.Now, target.IntervalMs, parsed.Metrics) with { MetricsUrl = url, Reason = target.Reason };
                // Retiring one consumer must not cancel a shared external read.
                lock (target.Publication)
                {
                    if (target.Retired || !IsCurrent()) continue;
                    target.Success = parsed.Status == PrometheusStreamParseStatus.Success;
                    if (admission.PublishLocal(sample)) queues?.Pulse();
                }
            }
            if (parsed.Status != PrometheusStreamParseStatus.Success)
            {
                logger.LogMetricsScrapeRejectedForReasonBytesRead(url, parsed.Status, parsed.BytesRead, parsed.LinesRead);
                RecordFailure("parse", ScalerState.InvalidMetric);
                return;
            }

            foreach (var c in consumers)
            {
                if (!IsCurrent()) return;
                if (c.Target?.Retired == true) continue;
                if (c.History && elapsed < historyTimeout)
                {
                    var values = consumers.Length == 1 && c.Target is null
                        ? parsed.Metrics : SelectHistory(parsed.Metrics, histories[c]);
                    if (c.Source is { } source)
                        PublishExternal(source, targetIdentity, values, invalid);
                    else if (values.Count > 0)
                        metricsStore.Add(timestamp, c.Name, targetIdentity, values);
                }
                if (c.Source is null && (c.History || elapsed < TimeoutFor(c)))
                    MetricsScrapingTelemetry.RecordSuccess(c.Name);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogMetricsScrapeTimedOutAfterSeconds(_metricsScrapingOptions.RequestTimeoutSeconds, url);
            RecordFailure("timeout", ScalerState.Timeout);
        }
        catch (Exception exception)
        {
            logger.LogMetricsScrapeErrorFor(exception, url);
            RecordFailure("exception", ScalerState.Unavailable);
        }
        finally
        {
            foreach (var c in consumers)
                if (c.Source is null) MetricsScrapingTelemetry.RecordDuration(c.Name, Stopwatch.GetElapsedTime(started));
        }
    }

    private void PublishExternal(ExternalMetricsSource source, string target, IReadOnlyDictionary<string, double> metrics,
        HashSet<string>? invalid)
    {
        if (!masterService.IsMaster) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (metrics.Count == 0 || invalid is { Count: > 0 } &&
            replicasService.Deployments.FindFunction(source.Function)?.Scale?.Triggers
                .Any(t => t.Source == source.Name && PromQlQueryCompiler.Compile(t.Query).ReferencedMetricNames.Any(invalid.Contains)) == true)
        {
            _externalSources.Record(source, ScalerState.InvalidMetric, now);
            return;
        }
        bool complete = metricsStore.TryAddComplete(now, source.Identity, target, metrics);
        _externalSources.Record(source, complete ? ScalerState.Valid : ScalerState.InvalidMetric, now);
    }

    private async Task PersistMetricsSnapshotIfDueAsync(CancellationToken stoppingToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (now < _nextPersistenceUtc)
            return;

        try
        {
            var record = metricsStore.CreateRecord();
            if (record.Store.Count == 0)
                return;

            var bytes = MemoryPackSerializer.Serialize(record);
            var version = Guid.NewGuid().ToByteArray();

            // Publish data first and the small version marker last. Followers only
            // read the large payload after observing the new marker.
            await databaseService.SetAsync(MetricsStoreKey, bytes, ThirtyMinutesInMilliseconds);
            await databaseService.SetAsync(
                MetricsStoreVersionKey,
                version,
                ThirtyMinutesInMilliseconds);

            _lastHydratedVersion = version.ToArray();
            _lastLegacyPayloadHash = null;
            _nextPersistenceUtc = now + PersistenceInterval;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            logger.LogUnableToPersistMetricsStoreTo(e);
        }
    }

    private async Task TryHydrateMetricsFromDatabaseAsync(CancellationToken stoppingToken)
    {
        try
        {
            var version = await databaseService.GetAsync(MetricsStoreVersionKey);
            if (version is { Length: > 0 })
            {
                if (_lastHydratedVersion is not null &&
                    version.AsSpan().SequenceEqual(_lastHydratedVersion))
                {
                    return;
                }
            }
            else
            {
                // Compatibility with a scraper from an older rolling deployment.
                // The old writer has no version key, so inspect the legacy payload
                // at the new 30-second persistence cadence and synthesize a version
                // from its hash.
                var now = DateTimeOffset.UtcNow;
                if (now < _nextLegacyHydrationUtc)
                    return;
                _nextLegacyHydrationUtc = now + PersistenceInterval;
            }

            var bytes = await databaseService.GetAsync(MetricsStoreKey);
            if (bytes is null || bytes.Length == 0)
                return;

            byte[]? legacyPayloadHash = null;
            if (version is not { Length: > 0 })
            {
                legacyPayloadHash = SHA256.HashData(bytes);
                if (_lastLegacyPayloadHash is not null &&
                    legacyPayloadHash.AsSpan().SequenceEqual(_lastLegacyPayloadHash))
                {
                    return;
                }
            }

            var record = MemoryPackSerializer.Deserialize<MetricsStoreRecord>(bytes);
            if (record is null)
                return;

            metricsStore.ReplaceFromRecord(record);
            if (version is { Length: > 0 })
            {
                _lastHydratedVersion = version.ToArray();
                _lastLegacyPayloadHash = null;
            }
            else
            {
                _lastLegacyPayloadHash = legacyPayloadHash;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            logger.LogUnableToHydrateMetricsStoreFrom(e);
        }
    }

}
