using SlimFaas.Kubernetes;
using NodaTime;
using System.Globalization;
using Microsoft.Extensions.Options;
using SlimFaas.Options;
using SlimFaas.Database;
using SlimFaas.Endpoints;
using SlimFaas.Scaling;
using SlimFaas.Streams;

using ZLinq;

namespace SlimFaas;

public interface IReplicasService
{
    DeploymentsInformations Deployments { get; }
    Task<DeploymentsInformations> SyncDeploymentsAsync(string kubeNamespace);
    Task CheckScaleAsync(string kubeNamespace);
    Task CheckScaleAsync(string kubeNamespace, CancellationToken leadership) =>
        leadership.IsCancellationRequested ? Task.CompletedTask : CheckScaleAsync(kubeNamespace);
}

public class ReplicasService(
    IKubernetesService kubernetesService,
    HistoryHttpMemoryService historyHttpService,
    AutoScaler autoScaler,
    ILogger<ReplicasService> logger,
    IRequestedMetricsRegistry metricsRegistry,
    IOptions<SlimFaasOptions> slimFaasOptions,
    Func<DateTime>? nowProvider = null,
    ScalingDiagnosticsStore? diagnostics = null,
    ExternalMetricsSourceStore? externalSources = null,
    StreamDemandStore? streamDemand = null,
    FunctionProtocolDiscovery? protocols = null,
    AdmissionState? admission = null,
    IHttpClientFactory? clients = null,
    NetworkActivityTracker? tracker = null)
    : IReplicasService
{
    private readonly bool _isTurnOnByDefault = slimFaasOptions.Value.PodScaledUpByDefaultWhenInfrastructureHasNeverCalled;

    private readonly Func<DateTime> _nowProvider = nowProvider ?? (() => DateTime.UtcNow);
    private IReadOnlyDictionary<string, HttpPressure>? _lastHttp;

    // On part du principe que DeploymentsInformations est (quasi) immuable.
    private DeploymentsInformations _deployments = new(
        new List<DeploymentInformation>(),
        new SlimFaasDeploymentInformation(1, new List<PodInformation>()),
        new List<PodInformation>());

    // Lecture sans verrou puisque _deployments est remplacé atomiquement.
    // The returned snapshot must never be mutated by consumers.
    public DeploymentsInformations Deployments => Volatile.Read(ref _deployments);

    // souvent Reason = "Unschedulable", message contenant "exceeded quota", "Insufficient cpu", etc.
    static bool IsInfrastructureFailure(PodInformation pod) =>
        !string.IsNullOrEmpty(pod.StartFailureReason);

    public async Task<DeploymentsInformations> SyncDeploymentsAsync(string kubeNamespace)
    {
        DeploymentsInformations deployments = await kubernetesService.ListFunctionsAsync(kubeNamespace, Deployments);

        if (!slimFaasOptions.Value.BaseFunctionUrl.Contains("{pod_ip}", StringComparison.Ordinal) &&
            deployments.Functions.Any(f => f.Admission?.SelectPod == true))
        {
            foreach (var invalid in deployments.Functions.Where(f => f.Admission?.SelectPod == true))
                logger.LogInvalidAdmissionRouting(invalid.Deployment);
            deployments = deployments with
            {
                Functions = deployments.Functions.Where(f => f.Admission?.SelectPod != true).ToArray()
            };
        }

        // 🔍 Enregistrer les métriques utilisées par les triggers
        foreach (var f in deployments.Functions)
        {
            if (f.Admission is { SelectPod: true } policy)
            {
                if (policy.Shared.MaxConcurrencyQuery is { } query)
                    metricsRegistry.RegisterFromQuery(query);
                foreach (var rule in policy.Shared.Rules)
                    metricsRegistry.RegisterFromQuery(rule.Query);
            }
            if (f.Scale?.Triggers is null)
                continue;

            foreach (var trigger in f.Scale.Triggers)
            {
                if (!string.IsNullOrWhiteSpace(trigger.Query))
                    metricsRegistry.RegisterFromQuery(trigger.Query);
            }
        }

        if (!ReferenceEquals(deployments, Deployments))
            protocols?.Update(deployments, slimFaasOptions.Value, kubeNamespace);

        if (!ReferenceEquals(deployments, Deployments))
            admission?.UpdatePolicies(deployments);

        // Remplacement atomique de l'instance.
        Interlocked.Exchange(ref _deployments, deployments);
        return deployments;
    }

    internal static ScaleTrigger HttpTrigger(int perPod) =>
        new(ScaleMetricType.AverageValue, "http_demand", "", perPod);

    public Task CheckScaleAsync(string kubeNamespace) => CheckScaleAsync(kubeNamespace, CancellationToken.None);

    private int ScrapeInterval(DeploymentInformation function) =>
        function.Scale?.ScrapeIntervalMilliseconds ?? slimFaasOptions.Value.MetricsScraping.ScrapeIntervalMilliseconds;

    private bool SameProviderInputs(DeploymentInformation old, DeploymentInformation current) =>
        ReferenceEquals(old, current) ||
        old.Replicas == current.Replicas && old.Namespace == current.Namespace && old.PodType == current.PodType &&
        old.Scale?.ScaleFromZero == current.Scale?.ScaleFromZero && ScrapeInterval(old) == ScrapeInterval(current) &&
        (old.Scale?.Triggers ?? []).SequenceEqual(current.Scale?.Triggers ?? []) &&
        (old.Scale?.Sources ?? []).SequenceEqual(current.Scale?.Sources ?? []);

    public async Task CheckScaleAsync(string kubeNamespace, CancellationToken leadership)
    {
        var currentDeployments = Deployments;
        string? diagnosticSession = diagnostics?.Session;
        var nowUtc = _nowProvider();
        long nowUnixSeconds = new DateTimeOffset(nowUtc).ToUnixTimeSeconds();

        // Read signals once, before dependency ordering, without consuming any scale policies.
        var evaluations = new Dictionary<string, ScalerEvaluation>(StringComparer.Ordinal);
        foreach (var function in currentDeployments.Functions)
        {
            if (leadership.IsCancellationRequested) return;
            if (function.Scale?.Triggers.Count > 0 &&
                (function.Replicas > 0 || function.Scale.ScaleFromZero))
            {
                try
                {
                    evaluations[function.Deployment] = await autoScaler.EvaluateAsync(function, nowUnixSeconds,
                        externalOnly: function.Replicas == 0, cancellationToken: leadership);
                }
                catch (OperationCanceledException) when (leadership.IsCancellationRequested) { return; }
            }
        }
        // A provider can take longer than the peer lifetime. Capture local activity
        // and peer demand together after all asynchronous evaluations.
        // Native Local and LIST can publish a fresh object on every pass.
        // Rebase demand on that inventory, discarding stale provider results.
        if (leadership.IsCancellationRequested) return;
        var evaluated = currentDeployments;
        currentDeployments = Deployments;
        HashSet<string>? missingEvaluation = null;
        if (!ReferenceEquals(evaluated, currentDeployments))
        {
            missingEvaluation = new(StringComparer.Ordinal);
            var prior = evaluated.Functions.ToDictionary(f => f.Deployment, StringComparer.Ordinal);
            foreach (var function in currentDeployments.Functions)
            {
                var old = prior.GetValueOrDefault(function.Deployment);
                if (old is not null && SameProviderInputs(old, function)) continue;
                evaluations.Remove(function.Deployment);
                missingEvaluation.Add(function.Deployment);
            }
        }
        nowUtc = _nowProvider();
        nowUnixSeconds = new DateTimeOffset(nowUtc).ToUnixTimeSeconds();
        foreach (var (name, evaluation) in evaluations)
        {
            ScalerTriggerResult[]? updated = null;
            for (int i = 0; i < evaluation.Triggers.Count; i++)
            {
                var trigger = evaluation.Triggers[i];
                var value = trigger.Result;
                var current = value.Observation?.Source is { } source ? externalSources?.Get(source.Identity) : null;
                // Every scrape replaces its observation, even on failure when
                // LastSuccess is unchanged. Check each source independently.
                if (value.ExpiresAtUnixSeconds is not { } expiry ||
                    expiry > nowUnixSeconds && (current is null || ReferenceEquals(current, value.Observation))) continue;
                updated ??= evaluation.Triggers.ToArray();
                var refreshed = new ScalerResult(current is { State: not ScalerState.Valid } ? current.State : ScalerState.Stale);
                if (current is { State: ScalerState.Valid } && !ReferenceEquals(current, value.Observation) &&
                    currentDeployments.FindFunction(name) is { Scale: { } scale } function)
                {
                    // Evaluate just this trigger against the newer local sample.
                    try
                    {
                        refreshed = await autoScaler.ReadTriggerAsync(
                            new(function.Namespace, name, scale, trigger.Trigger, nowUnixSeconds), leadership);
                    }
                    catch (OperationCanceledException) when (leadership.IsCancellationRequested) { return; }
                }
                updated[i] = trigger with { Result = refreshed };
            }
            if (updated is null) continue;
            evaluations[name] = new(updated);
            if (updated.Any(t => t.Result.State != ScalerState.Valid))
                (missingEvaluation ??= new(StringComparer.Ordinal)).Add(name);
        }
        var environment = CaptureEnvironment(currentDeployments, nowUtc);
        Dictionary<string, HttpPressure>? pressures = null;
        long maximumTicks = environment.HttpTicks.Values.DefaultIfEmpty(0).Max();
        var dependencyDemand = GetExternalDependencyDemand(currentDeployments, evaluations, environment.Work());
        diagnostics?.Retain(currentDeployments.Functions.AsValueEnumerable()
            .Select(static f => f.Deployment).ToHashSet(StringComparer.Ordinal));

        List<Task<ReplicaRequest?>> tasks = new();
        List<(DeploymentInformation Function, ScalingDecision Decision)>? reductions = null;

        foreach (DeploymentInformation deploymentInformation in currentDeployments.Functions)
        {
            var context = CaptureContext(currentDeployments, deploymentInformation, nowUtc,
                environment.HttpTicks, maximumTicks, dependencyDemand, _isTurnOnByDefault);
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogTimeLeftWithoutRequestForScale(deploymentInformation.Deployment, TimeSpan.FromTicks(context.EffectiveActivityTicks)
                        + TimeSpan.FromSeconds(context.TimeoutSeconds) - TimeSpan.FromTicks(nowUtc.Ticks));
            int currentScale = deploymentInformation.Replicas;
            evaluations.TryGetValue(deploymentInformation.Deployment, out var evaluation);
            (context, evaluation) = environment.Include(context, evaluation, out var pressure);
            if (pressure is not null)
                (pressures ??= new(StringComparer.Ordinal)).Add(deploymentInformation.Deployment, pressure);
            MetricsScalingDecision? metrics = null;
            if (ScalingDecisionCalculator.NeedsMetrics(context, evaluation))
                metrics = autoScaler.ComputeDecision(context.Function, nowUnixSeconds, evaluation!, recordDecision: false);
            var decision = ScalingDecisionCalculator.Calculate(context, evaluation, metrics,
                SourceDiagnostics(deploymentInformation, nowUnixSeconds));
            if (decision.Reasons.Any(r => r.Code == "InfrastructureBlocked"))
            {
                var failure = HasInfrastructurePodFailure(deploymentInformation);
                logger.LogSkipScaleUpForBecausePod(deploymentInformation.Deployment, failure?.Reason, failure?.Message);
            }
            int desiredReplicas = decision.Target;
            diagnostics?.Record(decision, deploymentInformation.Scale, diagnosticSession);

            if (desiredReplicas == currentScale ||
                desiredReplicas < currentScale && missingEvaluation?.Contains(deploymentInformation.Deployment) == true)
            {
                continue;
            }

            // An increase the metric policies did not produce (wake-up to ReplicasAtStart on
            // HTTP, schedule or dependency activity, external wake-up beyond the metric
            // target) must not consume the scale-up policy budget: the first metric-driven
            // scale-out after a scale-from-zero would otherwise wait a full policy period
            // (issue #370). The change is still recorded with its previous count, so the
            // scale-down budgets of #350 keep seeing it as an accepted addition; reductions
            // are never flagged.
            bool wakeUp = desiredReplicas > currentScale && (metrics is null || desiredReplicas != metrics.Target);
            if (desiredReplicas < currentScale)
                (reductions ??= []).Add((deploymentInformation, decision));
            else
                tasks.Add(ApplyScaleAsync(decision, diagnosticSession, wakeUp, kubeNamespace,
                    deploymentInformation, leadership));
        }

        // Only a live pass advances confirmation. Previews and rechecks discard their projections.
        Volatile.Write(ref _lastHttp, pressures);
        if (tasks.Count > 0 || reductions is not null)
        {
            try
            {
                if (reductions is not null)
                {
                    var checkedInputs = environment;
                    if (clients is not null && tracker is not null && currentDeployments.SlimFaas.Pods.Count > 1)
                    {
                        var remote = await ScalingLeaderClient.PendingCallsAsync(clients, tracker.NodeId,
                            currentDeployments, slimFaasOptions.Value, kubeNamespace, leadership);
                        checkedInputs = RecheckReductions(reductions, environment, evaluations, remote, diagnosticSession);
                    }
                    foreach (var (function, decision) in reductions)
                    {
                        // A preceding ScaleAsync may itself publish a new inventory or start work.
                        if (leadership.IsCancellationRequested || !ReferenceEquals(Deployments, checkedInputs.Deployments) ||
                            !ReferenceEquals(historyHttpService.View, environment.Activity)) break;
                        if (HasNewActivity(function, checkedInputs)) continue;
                        tasks.Add(ApplyScaleAsync(decision, diagnosticSession, false, kubeNamespace, function, leadership));
                    }
                }
                await Task.WhenAll(tasks);
            }
            finally
            {
                // Preserve successful writes even if another function's write failed.
                var requestsByDeployment = tasks.AsValueEnumerable().Where(static t => t.IsCompletedSuccessfully)
                    .Select(static t => t.Result).Where(static r => r is not null)
                    .ToDictionary(static r => r!.Deployment, static r => r!, StringComparer.Ordinal);
                var updatedFunctions = currentDeployments.Functions.AsValueEnumerable().Select(function =>
                    requestsByDeployment.TryGetValue(function.Deployment, out var request)
                        ? function with { Replicas = request.Replicas } : function).ToList();
                Interlocked.CompareExchange(ref _deployments, currentDeployments with { Functions = updatedFunctions }, currentDeployments);
            }
        }
    }

    private async Task<ReplicaRequest?> ApplyScaleAsync(ScalingDecision decision, string? session,
        bool wakeUp, string kubeNamespace, DeploymentInformation function, CancellationToken leadership)
    {
        try
        {
            var request = new ReplicaRequest(Replicas: decision.Target, Deployment: function.Deployment,
                Namespace: kubeNamespace, PodType: function.PodType);
            logger.LogScaleFromTo(request.Deployment, decision.CurrentReplicas, request.Replicas);
            diagnostics?.Record(decision with { Application = "Sent" }, function.Scale, session);
            if (leadership.IsCancellationRequested) return null;
            var result = await kubernetesService.ScaleAsync(request);
            // Native stream and HTTP triggers also spend the policy budget, even with no configured triggers.
            if (result is not null && decision.Triggers.Count > 0)
                autoScaler.RecordAppliedDecision(decision.Function, new DateTimeOffset(_nowProvider()).ToUnixTimeSeconds(),
                    decision.CurrentReplicas, result.Replicas, wakeUp);
            diagnostics?.Record(decision with { Application = result is null ? "Failed" : "Accepted",
                AcceptedReplicas = result?.Replicas }, function.Scale, session);
            return result;
        }
        catch
        {
            diagnostics?.Record(decision with { Application = "Failed" }, function.Scale, session);
            throw;
        }
    }

    // Peer I/O is the last await before reductions. Capture demand once afterwards,
    // reusing provider results only while their source and expiry still match.
    private ScalingEnvironment RecheckReductions(
        List<(DeploymentInformation Function, ScalingDecision Decision)> reductions,
        ScalingEnvironment original, Dictionary<string, ScalerEvaluation> evaluations, HashSet<string>? remote, string? session)
    {
        var current = Deployments;
        var peers = original.Deployments.SlimFaas.Pods;
        if (remote is null || peers.Count != current.SlimFaas.Pods.Count ||
            current.SlimFaas.Pods.Any(p => !peers.Any(old => old.Name == p.Name && old.Uid == p.Uid &&
                old.Started == p.Started && old.IsTerminating == p.IsTerminating)))
        {
            foreach (var (function, decision) in reductions) Hold(decision, function.Scale);
            reductions.Clear();
            return original;
        }

        var now = _nowProvider();
        long seconds = new DateTimeOffset(now).ToUnixTimeSeconds();
        var fresh = CaptureEnvironment(current, now, remote);
        var work = fresh.Work();
        var previous = ReferenceEquals(original.Deployments, current) ? null :
            original.Deployments.Functions.ToDictionary(f => f.Deployment, StringComparer.Ordinal);
        HashSet<string>? stale = null;
        foreach (var function in current.Functions)
        {
            string name = function.Deployment;
            if (previous is not null && (!previous.TryGetValue(name, out var old) || !SameProviderInputs(old, function)) ||
                evaluations.TryGetValue(name, out var value) && value.Triggers.Any(t =>
                    t.Result.ExpiresAtUnixSeconds <= seconds || t.Result.Observation is { Source: { } source } sample &&
                    !ReferenceEquals(externalSources?.Get(source.Identity), sample)))
                (stale ??= new(StringComparer.Ordinal)).Add(name);
        }
        var dependencies = GetExternalDependencyDemand(current, evaluations, work, stale);
        long max = fresh.HttpTicks.Values.DefaultIfEmpty().Max();
        reductions.RemoveAll(candidate =>
        {
            var (prior, decision) = candidate;
            string name = prior.Deployment;
            var function = previous is null ? prior : current.FindFunction(name);
            if (function is not null && stale?.Contains(name) != true)
            {
                var context = CaptureContext(current, function, now, fresh.HttpTicks, max, dependencies, _isTurnOnByDefault);
                evaluations.TryGetValue(name, out var evaluation);
                (context, evaluation) = fresh.Include(context, evaluation, out _);
                // Reuse the preview calculation. No second recommendation or policy debit.
                var metrics = ScalingDecisionCalculator.NeedsMetrics(context, evaluation)
                    ? ScalingDecisionCalculator.PreviewMetrics(context, evaluation!, autoScaler.CaptureHistory(name)) : null;
                if (ScalingDecisionCalculator.Calculate(context, evaluation, metrics).Target == decision.Target)
                    return false;
            }
            Hold(decision, prior.Scale);
            return true;
        });
        return fresh;

        void Hold(ScalingDecision decision, ScaleConfig? scale) =>
            diagnostics?.Record(decision with { Application = "NotRequired", Target = decision.CurrentReplicas,
                Action = "Hold", Reasons = [.. decision.Reasons, new("MissingGateway", "Demand changed or is incomplete.")] },
                scale, session);
    }

    private bool HasNewActivity(DeploymentInformation target, ScalingEnvironment snapshot)
    {
        foreach (var source in snapshot.Deployments.Functions)
        {
            if (!target.ReplicasStartAsSoonAsOneFunctionRetrieveARequest &&
                source.Deployment != target.Deployment && source.DependsOn?.Contains(target.Deployment) != true) continue;
            if (historyHttpService.HasActiveCalls(source.Deployment) ||
                historyHttpService.GetTicksLastCall(source.Deployment) > snapshot.HttpTicks[source.Deployment]) return true;
        }
        return false;
    }

    internal ScalingEnvironment CaptureSimulationEnvironment(DateTime nowUtc) => CaptureEnvironment(Deployments, nowUtc);

    private ScalingEnvironment CaptureEnvironment(DeploymentsInformations deployments, DateTime nowUtc,
        HashSet<string>? pending = null)
    {
        // A peer may have just applied its last call and stopped reporting it.
        // The leader applied the batch before replying. Its local snapshot
        // can veto a reduction, never substitute for the regular read barrier.
        var applied = pending is null ? null : historyHttpService.ReadApplied?.Invoke();
        var activity = historyHttpService.View;
        var peers = deployments.Functions.Any(f => f.Admission?.SelectPod == true)
            ? admission?.CapturePeers(deployments) : null;
        var previous = Volatile.Read(ref _lastHttp);
        var http = peers is null ? null : deployments.Functions.Where(f => f.Admission?.SelectPod == true)
            .ToDictionary(f => f.Deployment, f => HttpScalingDemand.Capture(f, admission!, peers,
                previous?.GetValueOrDefault(f.Deployment)), StringComparer.Ordinal);
        HashSet<string>? blocked = null;
        var ticks = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var f in deployments.Functions)
        {
            bool active = historyHttpService.HasActiveCalls(f.Deployment);
            long last = active ? nowUtc.Ticks : historyHttpService.GetTicksLastCall(f.Deployment);
            if (applied is { } data)
                last = Math.Max(last, Math.Min(nowUtc.Ticks, SlimDataService.ActivityTick(data, f.Deployment, nowUtc.Ticks)));
            // CaptureContext consumes the caller's timestamp for each direct dependency.
            if (active || pending?.Contains(f.Deployment) == true || activity?.Covers(f.Deployment) == false)
            {
                (blocked ??= new(StringComparer.Ordinal)).Add(f.Deployment);
                if (f.DependsOn is { } dependencies) blocked.UnionWith(dependencies);
            }
            if (http?.TryGetValue(f.Deployment, out var observed) == true)
                last = Math.Max(last, Math.Min(nowUtc.Ticks, observed.Demand.RecentTicks));
            ticks.Add(f.Deployment, last);
        }
        return new(deployments, ticks, _isTurnOnByDefault, nowUtc, streamDemand?.Capture(), http, peers?.Incomplete == true, activity, blocked);
    }

    internal IReadOnlyList<ScalingSourceDiagnostic> SourceDiagnostics(DeploymentInformation function, long now)
        => (function.Scale?.Sources ?? []).Where(s => s is not null).Select(source =>
        {
            var resolved = ExternalMetricsSource.Resolve(function.Namespace, function.Deployment, function.Scale!, source.Name);
            var observation = resolved is null ? null : externalSources?.Get(resolved.Identity);
            int interval = ScrapeInterval(function);
            string state = resolved is null ? "Misconfigured" : observation?.State == ScalerState.Valid &&
                now - observation.LastSuccess >= interval * 3 / 1000.0 ? "Stale" : observation?.State.ToString() ?? "Unavailable";
            return new ScalingSourceDiagnostic(source.Name, state,
                observation?.LastSuccess > 0 ? observation.LastSuccess * 1000 : null, interval);
        }).ToArray();

    internal static ScalingFunctionContext CaptureContext(DeploymentsInformations deployments, DeploymentInformation function,
        DateTime nowUtc, IReadOnlyDictionary<string, long> ticks, long maximumTicks,
        IReadOnlySet<string> dependencyDemand, bool turnOnByDefault)
    {
        long http = ticks.GetValueOrDefault(function.Deployment);
        long effective = function.ReplicasStartAsSoonAsOneFunctionRetrieveARequest ? maximumTicks : http;
        if (turnOnByDefault && effective == 0) effective = nowUtc.Ticks;
        long? schedule = GetLastTicksFromSchedule(function, nowUtc);
        if (schedule > effective) effective = schedule.Value;
        foreach (var dependent in deployments.Functions.Where(f => f.DependsOn?.Contains(function.Deployment) == true))
            effective = Math.Max(effective, ticks.GetValueOrDefault(dependent.Deployment));
        var window = GetScheduleWindow(function, nowUtc);
        var scheduled = window?.MinActiveReplicas is not null || window?.MinIdleReplicas is not null
            ? function with { ReplicasAtStart = window.MinActiveReplicas ?? function.ReplicasAtStart,
                ReplicasMin = window.MinIdleReplicas ?? function.ReplicasMin }
            : function;
        return new(scheduled, nowUtc, http, schedule, effective,
            window?.Value ?? function.TimeoutSecondBeforeSetReplicasMin, dependencyDemand.Contains(function.Deployment),
            DependsOnReady(deployments, function, nowUtc), HasInfrastructurePodFailure(function)?.Reason);
    }

    internal static HashSet<string> GetExternalDependencyDemand(DeploymentsInformations deployments,
        IReadOnlyDictionary<string, ScalerEvaluation> evaluations, IReadOnlyDictionary<string, long>? streamDemand = null,
        IReadOnlySet<string>? stale = null)
    {
        var functions = deployments.Functions.ToDictionary(f => f.Deployment, StringComparer.Ordinal);
        var demanded = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(evaluations.Where(e => e.Value.HasActiveExternalSignal).Select(e => e.Key)
            .Concat(streamDemand?.Where(item => item.Value > 0).Select(item => item.Key) ?? []));
        if (stale is not null)
            foreach (string source in stale) pending.Push(source);
        while (pending.TryPop(out var name))
        {
            if (!visited.Add(name) || !functions.TryGetValue(name, out var function)) continue;
            foreach (var dependency in function.DependsOn ?? [])
                if (functions.ContainsKey(dependency))
                {
                    demanded.Add(dependency);
                    pending.Push(dependency);
                }
        }
        return demanded;
    }

    private static ZonedDateTime LocalNow(DateTime nowUtc, string zoneId) =>
        Instant.FromDateTimeUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).InZone(DateTimeZoneProviders.Tzdb[zoneId]);

    private static bool TryLocalTime(string text, out LocalTime time)
    {
        time = default;
        var span = text.AsSpan();
        int separator = span.IndexOf(':');
        if (separator < 0 ||
            !int.TryParse(span[..separator], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hour) ||
            !int.TryParse(span[(separator + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minute) ||
            hour is < 0 or > 23 || minute is < 0 or > 59)
            return false;
        time = new LocalTime(hour, minute);
        return true;
    }

    private static Instant Occurrence(LocalDate date, LocalTime time, DateTimeZone zone) =>
        date.At(time).InZoneLeniently(zone).ToInstant();

    public static long? GetLastTicksFromSchedule(DeploymentInformation deploymentInformation, DateTime nowUtc)
    {
        var schedule = deploymentInformation.Schedule;
        if (schedule?.Default?.WakeUp is not { Count: > 0 } times) return null;
        var local = LocalNow(nowUtc, schedule.TimeZoneID);
        Instant? latest = null;
        foreach (var text in times)
        {
            if (!TryLocalTime(text, out var time)) continue;
            var occurrence = Occurrence(local.Date, time, local.Zone);
            if (occurrence > local.ToInstant())
                occurrence = Occurrence(local.Date.PlusDays(-1), time, local.Zone);
            if (latest is null || occurrence > latest) latest = occurrence;
        }
        return latest?.ToDateTimeUtc().Ticks;
    }

    private static ScaleDownTimeout? GetScheduleWindow(DeploymentInformation function, DateTime nowUtc)
    {
        var schedule = function.Schedule;
        if (schedule?.Default?.ScaleDownTimeout is not { Count: > 0 } windows) return null;
        var local = LocalNow(nowUtc, schedule.TimeZoneID);
        ScaleDownTimeout? active = null, previous = null;
        Instant? latestToday = null, latestYesterday = null;
        int valid = 0;
        foreach (var window in windows)
        {
            if (!TryLocalTime(window.Time, out var time)) continue;
            valid++;
            var occurrence = Occurrence(local.Date, time, local.Zone);
            if (occurrence <= local.ToInstant())
            {
                if (latestToday is null || occurrence > latestToday)
                    (active, latestToday) = (window, occurrence);
            }
            else if (active is null && windows.Count > 1)
            {
                occurrence = Occurrence(local.Date.PlusDays(-1), time, local.Zone);
                if (latestYesterday is null || occurrence > latestYesterday)
                    (previous, latestYesterday) = (window, occurrence);
            }
        }
        // A lone checkpoint uses deployment defaults before its start each day.
        return active ?? (valid > 1 ? previous : null);
    }

    public static int GetTimeoutSecondBeforeSetReplicasMin(DeploymentInformation deploymentInformation, DateTime nowUtc)
        => GetScheduleWindow(deploymentInformation, nowUtc)?.Value ?? deploymentInformation.TimeoutSecondBeforeSetReplicasMin;

    private static bool DependsOnReady(
        DeploymentsInformations deployments,
        DeploymentInformation deploymentInformation, DateTime nowUtc)
    {
        if (deploymentInformation.DependsOn == null) return true;

        foreach (string dependOn in deploymentInformation.DependsOn)
        {
            if (DependencyReference.TryGetLocalProcessName(dependOn, out _))
            {
                if (!DependencyReference.IsLocalProcessReady(deployments, dependOn))
                    return false;
                continue;
            }

            if (deployments.Functions
                .Where(f => f.Deployment == dependOn)
                .Any(f => f.Pods.Count(p => p.Ready.HasValue && p.Ready.Value) <
                    (GetScheduleWindow(f, nowUtc)?.MinActiveReplicas ?? f.ReplicasAtStart)))
            {
                return false;
            }
        }
        return true;
    }

    private static (string Reason, string? Message)? HasInfrastructurePodFailure(DeploymentInformation deploymentInformation)
    {
        if (deploymentInformation.Pods.Count == 0)
        {
            return null;
        }

        foreach (var pod in deploymentInformation.Pods)
        {
            if (IsInfrastructureFailure(pod))
            {
                return (pod.StartFailureReason!, pod.StartFailureMessage);
            }
        }

        return null;
    }

}
