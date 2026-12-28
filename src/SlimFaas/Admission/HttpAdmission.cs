using System.Collections.Frozen;
using SlimFaas.Database;
using DotNext;
using DotNext.Net.Cluster.Consensus.Raft;
using Microsoft.Extensions.Options;
using SlimData;
using SlimData.Commands;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas;

internal sealed record DispatchLease(string? BaseUrl, string? Uid, HttpAdmissionMutation? Reservation, int Error = 0)
{
    internal string? RoutingTarget { get; init; }
    internal QueueDispatchDeadline? Deadline { get; set; }
    internal bool TransportStarted { get; set; }
    internal DispatchWindow? Dispatches { get; init; }
    internal FunctionLoad? DefaultLoad { get; private set; }

    internal static DispatchLease Default(string name, IReplicasService replicas, HttpAdmission? admission,
        QueueDispatchDeadline deadline, bool track)
    {
        var lease = new DispatchLease(null, null, null);
        if (track) lease.DefaultLoad = admission!.TrackDefault(name);
        lease.Deadline = deadline with { IsCurrent = Recheck };
        return lease;

        bool Recheck()
        {
            var current = replicas.Deployments.FindFunction(name);
            if (current is null || current.Admission is { Sync.Mode: not AdmissionMode.Default }) return false;
            if (current.Admission?.Async.UseMetrics != true) return true;
            lease.DefaultLoad ??= admission?.TrackDefault(name);
            return lease.DefaultLoad is not null;
        }
    }
}

public sealed class HttpAdmission(AdmissionState state, IReplicasService replicas, IDatabaseService db,
    ISupplier<SlimDataPayload> data, IRaftCluster cluster, IOptions<SlimFaasOptions> options, ILogger<HttpAdmission> logger,
    IHostApplicationLifetime? lifetime) : IHostedService
{
    public HttpAdmission(AdmissionState state, IReplicasService replicas, IDatabaseService db,
        ISupplier<SlimDataPayload> data, IRaftCluster cluster, IOptions<SlimFaasOptions> options, ILogger<HttpAdmission> logger)
        : this(state, replicas, db, data, cluster, options, logger, null) { }

    private long _nextWarning;
    private readonly Lock _releaseGate = new();
    private readonly Dictionary<string, Task> _releases = new(StringComparer.Ordinal);

    Task IHostedService.StartAsync(CancellationToken cancellationToken)
    {
        state.ReadQueues = data.Invoke;
        state.ReadTerm = () => cluster.AuditTrail.Term;
        state.HasConsensus = () => !cluster.ConsensusToken.IsCancellationRequested;
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // FinishAsync can detach a confirmed release just before ApplicationStopping.
        // Join the existing publications before the database is disposed.
        Task[] pending;
        lock (_releaseGate) pending = [.. _releases.Values];
        if (pending.Length == 0) return;
        try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException ex) { logger.LogAdmissionSyncFailed(ex); }
    }

    internal FunctionLoad TrackDefault(string name)
    {
        var load = state.Load(name);
        load.StartDefault();
        return load;
    }

    internal bool RoutesToPod => options.Value.BaseFunctionUrl.Contains("{pod_ip}", StringComparison.Ordinal);

    internal string Address(PodInformation pod) => pod.EndpointUrl ??
        SendClient.BuildPodTargetUrl(options.Value.BaseFunctionUrl, "", pod.Ip, pod.Ports!);

    internal async Task<DispatchLease> EnterAsync(DeploymentInformation initial, CancellationToken token,
        long? localReselectionStarted = null)
    {
        string name = initial.Deployment;
        var sync = initial.Admission!.Sync;
        var timeout = TimeSpan.FromSeconds(sync.MaxWaitSeconds ?? initial.Configuration.DefaultSync.HttpTimeout);
        var load = state.Load(name);
        long started = localReselectionStarted ?? state.Clock.GetTimestamp();
        long waitingSince = localReselectionStarted is null ? started : state.Clock.GetTimestamp();
        LinkedListNode<FunctionLoad.Waiter>? waiter = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                long version = state.Changed.Version;
                var remaining = timeout - state.Clock.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) return Reject(503);
                var f = replicas.Deployments.FindFunction(name);
                if (f?.Admission is null ||
                    localReselectionStarted.HasValue && f.Admission.Sync.Mode != AdmissionMode.Local) return Reject(503);
                bool local = f.Admission.Sync.Mode == AdmissionMode.Local;
                Task? slot = local && waiter is not null ? load.ObserveLocalSlot(waiter.Value) : null;
                if (f.EndpointReady)
                {
                    if (f.Admission.Sync.Mode == AdmissionMode.Default && f.Pods.Any(p => p.Ready == true))
                    {
                        if (state.Clock.GetElapsedTime(started) >= timeout) return Reject(503);
                        return DispatchLease.Default(name, replicas, this, new(state.Clock, timeout.Ticks, started),
                            f.Admission.Async.UseMetrics);
                    }
                    if (f.Admission.Sync.Mode != AdmissionMode.Default &&
                        (!f.Admission.Strict || load.CanAttempt(waiter, f.NumberParallelRequest)))
                    {
                        var lease = await TryStartAsync(f, load, started, timeout, waiter is not null, token);
                        if (lease is not null)
                        {
                            if (waiter is not null && lease.Uid is not null)
                            {
                                load.StopWaiting(waiter, confirmed: true);
                                waiter = null;
                                AdmissionTelemetry.Wait.Record(state.Clock.GetElapsedTime(waitingSince).TotalMilliseconds);
                            }
                            return lease;
                        }
                    }
                }
                if (state.Clock.GetElapsedTime(started) >= timeout) return Reject(503);
                waiter ??= load.TryWait(sync.MaxPendingPerGateway);
                if (waiter is null) return Reject(429);
                if (local && slot is null) continue;
                var left = timeout - state.Clock.GetElapsedTime(started);
                if (left <= TimeSpan.Zero) return Reject(503);
                var interval = TimeSpan.FromMilliseconds(Math.Min(100, left.TotalMilliseconds));
                if (slot is null) await state.Changed.WaitForChangeAsync(version, interval, token);
                else
                {
                    try { await slot.WaitAsync(interval, state.Clock, token); }
                    catch (TimeoutException) { /* Recheck deployment changes and the original deadline. */ }
                }
            }
        }
        finally
        {
            if (waiter is not null)
            {
                load.StopWaiting(waiter);
                AdmissionTelemetry.Wait.Record(state.Clock.GetElapsedTime(waitingSince).TotalMilliseconds);
            }
        }
    }

    private static DispatchLease Reject(int status)
    {
        AdmissionTelemetry.Rejections.Add(1, new KeyValuePair<string, object?>("status", status));
        return new(null, null, null, status);
    }

    private async Task<DispatchLease?> TryStartAsync(DeploymentInformation f, FunctionLoad load,
        long started, TimeSpan timeout, bool waiting, CancellationToken token)
    {
        string name = f.Deployment;
        var strict = f.Admission!.Strict;
        var payload = strict ? data.Invoke() : default;
        var budget = strict ? load.ReadBudget(payload, name)?.Budget : null;
        if (strict && (budget?.Term != cluster.AuditTrail.Term || cluster.ConsensusToken.IsCancellationRequested))
            return null;
        int available = int.MaxValue;
        var eligible = strict ? Candidates(payload, name, budget!, state.Clock.GetUtcNow().Ticks, false, out available) : null;
        if (eligible is { Count: 0 }) return null;
        var pod = load.TryStart(f, state, out var dispatches, eligible is null ? null :
            p => eligible.Contains((AdmissionState.Identity(p), Proxy.RoutingTarget(p))), waiting, available);
        if (pod is null) return null;
        string uid = AdmissionState.Identity(pod);
        bool acquired = false;
        HttpAdmissionMutation? claim = null;
        try
        {
            if (state.Limit(f, pod, false, out var sample) == 0 ||
                sample is not null && sample.Term != cluster.AuditTrail.Term) return null;
            if (strict)
            {
                if (state.Clock.GetElapsedTime(started) >= timeout) return Reject(503);
                claim = Request(f, pod, budget!, sample, HttpAdmissionAction.Acquire);
                var operation = db.ExecuteHttpAdmissionAsync(claim);
                var remaining = timeout - state.Clock.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    _ = ReleaseLateAsync(operation, claim);
                    return Reject(503);
                }
                try
                {
                    if (!(await operation.WaitAsync(remaining, state.Clock, token)).Applied) return null;
                }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
                {
                    // Ordered SlimData delivery can commit after the caller has gone away.
                    _ = ReleaseLateAsync(operation, claim);
                    token.ThrowIfCancellationRequested();
                    return Reject(503);
                }
            }
            string address = Address(pod);
            if (!CurrentSyncTarget(name, uid, address, claim, out var current))
            {
                if (claim is not null) await ReleaseAsync(claim, false);
                return null;
            }
            if (current is not null) AdmissionTelemetry.Age.Record(state.Now - current.TimestampMs);
            var lease = new DispatchLease(address, uid, claim)
            {
                RoutingTarget = Proxy.RoutingTarget(pod),
                Dispatches = dispatches,
                Deadline = new(state.Clock, timeout.Ticks, started)
                {
                    IsCurrent = () => CurrentSyncTarget(name, uid, address, claim, out _)
                }
            };
            if (state.Clock.GetElapsedTime(started) >= timeout || token.IsCancellationRequested)
            {
                if (claim is not null) await ReleaseAsync(claim, false);
                token.ThrowIfCancellationRequested();
                return Reject(503);
            }
            acquired = true;
            return lease;
        }
        finally
        {
            // An invalid target cannot satisfy another waiter until the next sample.
            if (!acquired) load.Finish(uid, waiting, notify: false);
        }
    }

    private bool CurrentSyncTarget(string name, string uid, string address, HttpAdmissionMutation? claim,
        out PodSample? sample)
    {
        sample = null;
        var latest = replicas.Deployments.FindFunction(name);
        if (latest is not { EndpointReady: true, Admission: { } policy } ||
            policy.Sync.Mode == AdmissionMode.Default || policy.Strict != (claim is not null) ||
            latest.Pods.FirstOrDefault(p => AdmissionState.Ready(p) && AdmissionState.Identity(p) == uid) is not { } pod ||
            Address(pod) != address || state.Limit(latest, pod, false, out sample) == 0 ||
            sample is not null && sample.Term != cluster.AuditTrail.Term) return false;
        if (claim is null) return true;
        var budget = state.Load(name).ReadBudget(data.Invoke(), name)?.Budget;
        return claim.Term == cluster.AuditTrail.Term && !cluster.ConsensusToken.IsCancellationRequested &&
            budget?.Term == claim.Term && (budget.Revision == claim.Revision ||
                budget.Revision > claim.Revision && budget.Maximum > 0 &&
                budget.Pods.Any(p => p.Sync && p.Capacity > 0 && p.Incarnation == uid && p.Target == Proxy.RoutingTarget(pod)) &&
                budget.Slots.Any(s => s.Id == claim.Id && s.Owner == claim.Owner && s.Incarnation == uid &&
                    s.Target == Proxy.RoutingTarget(pod) && !s.Uncertain));
    }

    private async Task ReleaseLateAsync(Task<SlimDataBatchOperationResult> operation, HttpAdmissionMutation claim)
    {
        try
        {
            if ((await operation).Applied) await ReleaseAsync(claim, false);
        }
        catch (Exception ex) { logger.LogAdmissionSyncFailed(ex); }
    }

    internal async Task FinishAsync(string name, DispatchLease lease, bool uncertain)
    {
        lease.DefaultLoad?.Finish(string.Empty);
        if (lease.Uid is null) return;
        state.Load(name).Finish(lease.Uid);
        if (lease.Reservation is not null)
        {
            state.Changed.Pulse();
            await ReleaseAsync(lease.Reservation, uncertain);
        }
    }

    private async Task ReleaseAsync(HttpAdmissionMutation claim, bool uncertain)
    {
        var release = claim with { Action = uncertain ? HttpAdmissionAction.Uncertain : HttpAdmissionAction.Release };
        var settlement = BeginSettlement(release, claim.Id);
        if (!uncertain && lifetime?.ApplicationStopping.IsCancellationRequested == true)
        {
            await settlement.ConfigureAwait(false);
            return;
        }
        try { await settlement.WaitAsync(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false); }
        catch (TimeoutException) { /* The same charged claim continues settling in the background. */ }
    }

    private Task BeginSettlement(HttpAdmissionMutation mutation, string key)
    {
        // Each recovery owns one already-charged slot. Admission bounds this set by
        // committed capacity. Repeated cleanup of the same claim shares its task.
        Task release;
        TaskCompletionSource? start = null;
        lock (_releaseGate)
        {
            if (!_releases.TryGetValue(key, out var existing))
            {
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _releases.Add(key, release = start.Task);
            }
            else release = existing;
        }
        if (start is not null) _ = SettleAsync(mutation, key, start);
        return release;
    }

    private async Task SettleAsync(HttpAdmissionMutation release, string key, TaskCompletionSource completion)
    {
        var stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        // A graceful stop may start before an upstream finishes streaming. Keep
        // the original settlement alive briefly, including an in-flight publish.
        using var drain = stopping.CanBeCanceled && release.Action != HttpAdmissionAction.Uncertain
            ? new CancellationTokenSource() : null;
        using var registration = drain is null ? default :
            stopping.Register(static source => ((CancellationTokenSource)source!).CancelAfter(TimeSpan.FromSeconds(2)), drain);
        var deadline = drain?.Token ?? stopping;
        try
        {
            if (release.Action == HttpAdmissionAction.Uncertain)
            {
                AdmissionTelemetry.Unexpected.Add(1);
                logger.LogUncertainReservation(release.Function, release.Incarnation);
            }
            await PublishSettlementAsync(release, deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogAdmissionSyncFailed(ex); }
        finally
        {
            lock (_releaseGate) _releases.Remove(key);
            state.Changed.Pulse();
            completion.TrySetResult();
        }
    }

    private async Task<SlimDataBatchOperationResult> PublishSettlementAsync(HttpAdmissionMutation mutation,
        CancellationToken stopping)
    {
        int delayMs = 10;
        while (true)
        {
            stopping.ThrowIfCancellationRequested();
            try
            {
                return await db.ExecuteHttpAdmissionAsync(mutation).WaitAsync(stopping).ConfigureAwait(false);
            }
            catch (BatchQueueFullException)
            {
                // Only a rejection before publication is safe to resubmit.
                await Task.Delay(delayMs, stopping).ConfigureAwait(false);
                delayMs = Math.Min(500, delayMs * 2);
            }
        }
    }

    // Only a selection hint. SlimData validates the chosen pod again at commit.
    // Build this once outside the local load lock, including stream and queue work.
    internal static IReadOnlySet<(string Uid, string Target)> Candidates(SlimDataPayload payload, string function,
        HttpBudget budget, long now, bool asyncPath, out int available)
    {
        available = 0;
        var empty = FrozenSet<(string, string)>.Empty;
        // The common saturated sync path needs neither a boxed enumerator nor
        // a per-pod dictionary. Every synchronous claim counts immediately.
        if (budget.Grants.Count >= budget.Maximum) return empty;
        var occupancy = HttpOccupancy.Capture(payload, function, budget, now);
        int remaining = budget.Maximum - occupancy.Total();
        if (remaining <= 0) return empty;
        HashSet<(string Uid, string Target)> eligible = [];
        foreach (var policy in budget.Pods)
        {
            if (!(asyncPath ? policy.Async : policy.Sync)) continue;
            int used = occupancy.OnPod(policy.Incarnation, policy.Target);
            if (used >= policy.Capacity) continue;
            available += Math.Min(remaining - available, policy.Capacity - used);
            eligible.Add((policy.Incarnation, policy.Target));
        }
        return eligible;
    }

    private HttpAdmissionMutation Request(DeploymentInformation f, PodInformation pod, HttpBudget budget,
        PodSample? sample, HttpAdmissionAction action) => new()
    {
        Function = f.Deployment, Incarnation = AdmissionState.Identity(pod), Owner = state.Owner,
        Id = Guid.NewGuid().ToString("N"), Term = budget.Term, Revision = budget.Revision, Action = action,
        ValidUntilTicks = sample is null ? long.MaxValue : DateTimeOffset.FromUnixTimeMilliseconds(sample.ExpiresMs).Ticks
    };

    internal readonly record struct Leadership(long Term, CancellationToken Token);
    internal Leadership CaptureLeadership() => new(cluster.AuditTrail.Term, cluster.LeadershipToken);
    internal bool IsLeader(Leadership original) => !original.Token.IsCancellationRequested &&
        original.Term == cluster.AuditTrail.Term && !cluster.LeadershipToken.IsCancellationRequested;

    // Closed metrics need no occupancy lookup, even for a large Stream inventory.
    internal static bool HasEligibleTarget(AdmissionState state, DeploymentInformation function, long term)
    {
        foreach (var pod in function.Pods)
            if (AdmissionState.Ready(pod) && state.Limit(function, pod, true, out var sample) > 0 &&
                (sample is null || sample.Term == term)) return true;
        return false;
    }

    internal async Task<IList<QueueData>> DequeueAsync(DeploymentInformation f, ISlimFaasQueue queue,
        IReadOnlyList<QueueRunningReservation> running, int count, Leadership? leadership = null,
        string? lastReserved = null, CancellationToken stoppingToken = default)
    {
        var original = leadership ?? CaptureLeadership();
        if (!IsLeader(original) || stoppingToken.IsCancellationRequested) return [];
        bool strict = f.Admission!.Strict;
        bool filtered = !strict && f.Admission.Async.UseMetrics;
        if ((strict || filtered) && !HasEligibleTarget(state, f, original.Term)) return [];
        var payload = strict || filtered ? data.Invoke() : default;
        var budget = strict || filtered ? state.Load(f.Deployment).ReadBudget(payload, f.Deployment)?.Budget : null;
        if (filtered && budget is { Maximum: > 0 }) return [];
        if (strict && (budget?.Term != original.Term || cluster.LeadershipToken.IsCancellationRequested)) return [];
        long now = state.Clock.GetUtcNow().Ticks;
        var eligible = strict ? Candidates(payload, f.Deployment, budget!, now, true, out _) : null;
        if (eligible is { Count: 0 }) return [];
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var reservation in running)
            counts[reservation.ReservedIp] = counts.GetValueOrDefault(reservation.ReservedIp) + 1;
        if (filtered)
        {
            // Queue snapshots omit durable streams and live sync slots left
            // behind after disabling Strict. Count them once for all targets.
            var occupancy = HttpOccupancy.Capture(payload, f.Deployment, budget, now);
            count = Math.Min(count, f.NumberParallelRequest - occupancy.Total(running.Count));
            if (count <= 0) return [];
            foreach (var candidate in f.Pods)
            {
                string key = Proxy.RoutingTarget(candidate);
                counts[key] = occupancy.OnPod(AdmissionState.Identity(candidate), key, counts.GetValueOrDefault(key));
            }
        }
        // A single eligible pod receives the proposal. Break ties after the last committed target.
        int start = 0;
        if (lastReserved is not null)
            for (int i = 0; i < f.Pods.Count; i++)
                if (Proxy.RoutingTarget(f.Pods[i]) == lastReserved) { start = i + 1; break; }
        PodInformation? selected = null;
        PodSample? sample = null;
        int minimum = int.MaxValue, limit = 0;
        for (int i = 0; i < f.Pods.Count; i++)
        {
            var candidate = f.Pods[(start + i) % f.Pods.Count];
            if (!AdmissionState.Ready(candidate)) continue;
            string key = Proxy.RoutingTarget(candidate);
            int used = counts.GetValueOrDefault(key);
            if (used >= minimum || strict && !eligible!.Contains((AdmissionState.Identity(candidate), key))) continue;
            int capacity = state.Limit(f, candidate, true, out var current);
            if (capacity <= used || current is not null && current.Term != original.Term) continue;
            selected = candidate;
            minimum = used;
            limit = capacity;
            sample = current;
            if (minimum == 0) break;
        }
        if (selected is not { } pod || !IsLeader(original) || stoppingToken.IsCancellationRequested) return [];
        string target = Proxy.RoutingTarget(pod);
        int available = Math.Min(Math.Min(count, 1024), limit - minimum);
        if (available <= 0) return [];
        if (!strict && !filtered)
            return await queue.DequeueAsync(f.Deployment, available, Enumerable.Repeat(target, available).ToArray()) ?? [];
        var request = strict
            ? Request(f, pod, budget!, sample, HttpAdmissionAction.Dequeue) with { Count = available }
            : new HttpAdmissionMutation
            {
                Action = HttpAdmissionAction.DequeueFiltered, Function = f.Deployment,
                Id = Guid.NewGuid().ToString("N"), Term = original.Term, Count = available,
                Maximum = f.NumberParallelRequest,
                Pods = [new(target, AdmissionState.Identity(pod), limit, false, true)],
                ValidUntilTicks = sample is null ? long.MaxValue : DateTimeOffset.FromUnixTimeMilliseconds(sample.ExpiresMs).Ticks
            };
        if (request.Term != original.Term || !IsLeader(original) || stoppingToken.IsCancellationRequested) return [];
        var result = await db.ExecuteHttpAdmissionAsync(request);
        // The snapshot used to rank all targets is now stale. One proposal
        // per pass bounds global refusals independently of the pod count.
        if (!result.Applied || result.QueueItems is null) return [];
        foreach (var item in result.QueueItems)
            item.ProducerToken = StreamPublication.Token(f.Deployment, item.Id, item.TryNumber, request.Id);
        return result.QueueItems;
    }

    internal QueueDispatchDeadline Deadline(QueueData item, DeploymentInformation function, string target, string? address,
        Leadership? leadership = null, CancellationToken stoppingToken = default) =>
        new(state.Clock, item.LastRetryTimeTicks + item.HttpTimeoutTicks)
        {
            StopBeforeSend = stoppingToken,
            IsCurrent = () => (leadership is null || IsLeader(leadership.Value)) &&
                OwnsAttempt(function.Deployment, item) && (address is null
                    ? replicas.Deployments.FindFunction(function.Deployment) is { } latest &&
                        latest.Admission is not ({ Strict: true } or { Async.UseMetrics: true })
                    : AsyncAddress(function, target) == address)
        };

    internal Task ReturnUnsentAsync(string function, QueueData item, CancellationToken shutdown = default) =>
        item.ProducerToken is null ? Task.CompletedTask : ReturnUnsentAsync(function, item.Id, item.TryNumber, item.ProducerToken, shutdown);

    internal async Task ReturnUnsentAsync(string function, string id, int attempt, string token,
        CancellationToken shutdown = default)
    {
        var mutation = new HttpAdmissionMutation
        {
            Function = function, Id = id, Action = HttpAdmissionAction.ReturnUnsent,
            ProofHash = StreamPublication.HashText(token)
        };
        try
        {
            var result = shutdown.CanBeCanceled
                ? await PublishSettlementAsync(mutation, shutdown).ConfigureAwait(false)
                : await db.ExecuteHttpAdmissionAsync(mutation).ConfigureAwait(false);
            if (result.Applied) state.Changed.Pulse();
            else logger.LogUnsentAttemptRejected(function, id, attempt);
        }
        catch (BatchQueueFullException)
        {
            // Do not hold the remaining prepared bodies while the batch queue is saturated.
            _ = BeginSettlement(mutation, mutation.ProofHash);
        }
    }

    internal async Task<bool> FailPreparationAsync(string function, string id, int status, string token, bool strict)
    {
        var mutation = new HttpAdmissionMutation
        {
            Function = function, Id = id, Status = status,
            Action = strict ? HttpAdmissionAction.Response : HttpAdmissionAction.WorkerResponse,
            Source = "Preparation", ProofHash = StreamPublication.HashText(token)
        };
        try
        {
            if ((await db.ExecuteHttpAdmissionAsync(mutation).ConfigureAwait(false)).Applied) state.Changed.Pulse();
            return true;
        }
        catch (BatchQueueFullException)
        {
            _ = BeginSettlement(mutation, mutation.ProofHash);
            return false;
        }
    }

    internal bool OwnsAttempt(string function, QueueData message) =>
        HttpAdmissionStore.OwnsAttempt(data.Invoke(), function, message, state.Clock.GetUtcNow().Ticks);

    internal async Task ExpireCallbacksAsync(string function, Action<string> cleanup)
    {
        var payload = data.Invoke();
        string key = "Queue:" + function;
        var queue = payload.Queue(key);
        long now = state.Clock.GetUtcNow().Ticks;
        if (!queue.HasExpired(now) || payload.KeyValues.ContainsKey(DeadLetterKeys.Policy(function))) return;
        var load = state.Load(function);
        if (load.ReadBudget(payload, function) is not { Budget.Contracts.Count: > 0 } view) return;
        foreach (var item in load.ExpiredPage(queue, now))
        {
            if (!item.IsFinished(now) || HttpAdmissionStore.ExpiryProof(function, item, view.Budget) is not { } proof)
                continue;
            var result = await db.ExecuteHttpAdmissionAsync(new()
            {
                Action = HttpAdmissionAction.ExpireCallback, Function = function, Id = item.Id, ProofHash = proof
            }).ConfigureAwait(false);
            if (result.Applied)
            {
                var request = MemoryPack.MemoryPackSerializer.Deserialize<CustomRequest>(item.Value.Span);
                if (request.OffloadedFileId is { Length: > 0 } fileId) cleanup(fileId);
            }
        }
    }

    internal string? AsyncAddress(DeploymentInformation original, string target)
    {
        var latest = replicas.Deployments.FindFunction(original.Deployment);
        var selected = original.Pods.FirstOrDefault(p => Proxy.RoutingTarget(p) == target);
        if (cluster.LeadershipToken.IsCancellationRequested || latest is null || selected is null || latest.Pods.FirstOrDefault(p => AdmissionState.Ready(p) &&
            AdmissionState.Identity(p) == AdmissionState.Identity(selected)) is not { } current ||
            !latest.EndpointReady || (latest.Admission?.Strict == true) != (original.Admission?.Strict == true) ||
            (latest.Admission?.Async.UseMetrics == true) != (original.Admission?.Async.UseMetrics == true) ||
            Proxy.RoutingTarget(current) != target || Address(current) != Address(selected) ||
            state.Limit(latest, current, true, out var sample) == 0 ||
            sample is not null && sample.Term != cluster.AuditTrail.Term) return null;
        if (original.Admission?.Strict == true)
        {
            var budget = state.Load(latest.Deployment).ReadBudget(data.Invoke(), latest.Deployment)?.Budget;
            if (cluster.LeadershipToken.IsCancellationRequested || budget?.Term != cluster.AuditTrail.Term ||
                sample is not null && sample.Term != budget.Term ||
                !budget.Pods.Any(p => p.Async && p.Incarnation == AdmissionState.Identity(selected))) return null;
        }
        if (sample is not null) AdmissionTelemetry.Age.Record(state.Now - sample.TimestampMs);
        return Address(selected);
    }

    internal async Task<SlimDataBatchOperationResult> CompleteAsync(string function, string id, int status, string? token,
        string source, bool worker = false, CancellationToken shutdown = default)
    {
        var mutation = new HttpAdmissionMutation
        {
            Function = function, Id = id, Status = status, Source = source,
            Action = worker ? HttpAdmissionAction.WorkerResponse :
                source is "Callback" or "LegacyCallback" ? HttpAdmissionAction.Callback : HttpAdmissionAction.Response,
            ProofHash = token is null ? null : StreamPublication.HashText(token)
        };
        var result = shutdown.CanBeCanceled
            ? await PublishSettlementAsync(mutation, shutdown).ConfigureAwait(false)
            : await db.ExecuteHttpAdmissionAsync(mutation).ConfigureAwait(false);
        if (result.Applied && result.ElementId == id && token is null && source is "Callback" or "LegacyCallback")
        {
            long now = state.Now;
            long next = Volatile.Read(ref _nextWarning);
            if (now >= next && Interlocked.CompareExchange(ref _nextWarning, now + 60000, next) == next)
                logger.LogLegacyCallback(function);
        }
        if (result.Applied) state.Changed.Pulse();
        return result;
    }
}
