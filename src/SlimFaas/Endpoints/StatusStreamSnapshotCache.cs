using System.Text.Json;
using Microsoft.Extensions.Options;
using SlimFaas.Database;
using SlimFaas.Jobs;
using SlimFaas.Kubernetes;
using SlimFaas.Options;

namespace SlimFaas.Endpoints;

public interface IStatusStreamSnapshotCache
{
    Task<string> GetStateFrameAsync(bool includeRecentActivity, CancellationToken ct);
    Task<string> GetStateFrameAsync(bool includeRecentActivity, bool includeDeadLetters, CancellationToken ct) =>
        GetStateFrameAsync(includeRecentActivity, ct);
}

public sealed class StatusStreamSnapshotCache : IStatusStreamSnapshotCache, IDisposable
{
    private static readonly CountType[] QueueCountTypes =
    [
        CountType.Available,
        CountType.Running,
        CountType.WaitingForRetry
    ];

    private readonly IReplicasService _replicasService;
    private readonly FunctionStatusCache _functionStatusCache;
    private readonly NetworkActivityTracker _activityTracker;
    private readonly ISlimFaasQueue _slimFaasQueue;
    private readonly IOptions<SlimFaasOptions> _slimFaasOptions;
    private readonly IJobConfiguration? _jobConfiguration;
    private readonly IJobService? _jobService;
    private readonly IScheduleJobService? _scheduleJobService;
    private readonly IJobQueue? _jobQueue;
    private readonly ILogger<StatusStreamSnapshotCache> _logger;
    private readonly StatusLeader? _leader;
    private readonly SlimDataBatchMetrics? _batchMetrics;
    private readonly AdmissionState? _admission;
    private readonly SlimFaas.DeadLetters.IDeadLetterService? _deadLetters;

    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly SemaphoreSlim _queuesLock = new(1, 1);
    private readonly SemaphoreSlim _jobsLock = new(1, 1);

    public void Dispose()
    {
        _stateLock.Dispose();
        _queuesLock.Dispose();
        _jobsLock.Dispose();
    }

    private string? _cachedStateFrameWithoutRecentActivity;
    private DateTimeOffset _stateExpiresAt;

    private IList<QueueInfo>? _cachedQueues;
    private string _cachedQueuesKey = string.Empty;
    private DateTimeOffset _queuesExpiresAt;

    private sealed record JobSnapshot(IList<JobConfigurationStatus> Jobs, bool Available = true);
    private JobSnapshot? _cachedJobs;
    private DateTimeOffset _jobsExpiresAt;

    public StatusStreamSnapshotCache(
        IReplicasService replicasService,
        FunctionStatusCache functionStatusCache,
        NetworkActivityTracker activityTracker,
        ISlimFaasQueue slimFaasQueue,
        IOptions<SlimFaasOptions> slimFaasOptions,
        ILogger<StatusStreamSnapshotCache> logger,
        IJobConfiguration? jobConfiguration = null,
        IJobService? jobService = null,
        IScheduleJobService? scheduleJobService = null,
        StatusLeader? leader = null,
        IJobQueue? jobQueue = null,
        SlimFaas.DeadLetters.IDeadLetterService? deadLetters = null,
        SlimDataBatchMetrics? batchMetrics = null,
        AdmissionState? admission = null)
    {
        _replicasService = replicasService;
        _functionStatusCache = functionStatusCache;
        _activityTracker = activityTracker;
        _slimFaasQueue = slimFaasQueue;
        _slimFaasOptions = slimFaasOptions;
        _logger = logger;
        _jobConfiguration = jobConfiguration;
        _jobService = jobService;
        _scheduleJobService = scheduleJobService;
        _leader = leader;
        _batchMetrics = batchMetrics;
        _admission = admission;
        _jobQueue = jobQueue;
        _deadLetters = deadLetters;
    }

    public async Task<string> GetStateFrameAsync(bool includeRecentActivity, CancellationToken ct)
    {
        if (includeRecentActivity)
        {
            return await BuildStateFrameAsync(includeRecentActivity: true, ct).ConfigureAwait(false);
        }

        var now = DateTimeOffset.UtcNow;
        var cached = Volatile.Read(ref _cachedStateFrameWithoutRecentActivity);
        if (cached is not null && now < _stateExpiresAt)
        {
            return cached;
        }

        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_cachedStateFrameWithoutRecentActivity is not null && now < _stateExpiresAt)
            {
                return _cachedStateFrameWithoutRecentActivity;
            }

            var frame = await BuildStateFrameAsync(includeRecentActivity: false, ct).ConfigureAwait(false);
            _cachedStateFrameWithoutRecentActivity = frame;
            _stateExpiresAt = now.AddMilliseconds(Math.Max(1, _slimFaasOptions.Value.StatusStream.StateIntervalMilliseconds));
            return frame;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public Task<string> GetStateFrameAsync(bool includeRecentActivity, bool includeDeadLetters, CancellationToken ct) =>
        includeDeadLetters ? BuildStateFrameAsync(includeRecentActivity, ct, true) : GetStateFrameAsync(includeRecentActivity, ct);

    private async Task<string> BuildStateFrameAsync(bool includeRecentActivity, CancellationToken ct, bool includeDeadLetters = false)
    {
        var functions = _functionStatusCache.GetAllDetailed(_replicasService);
        var queues = await GetQueuesAsync(functions, ct).ConfigureAwait(false);
        var jobSnapshot = await GetJobsAsync(ct).ConfigureAwait(false);
        var inventory = _replicasService.Deployments;
        var slimFaasInfo = inventory.SlimFaas;
        var leaderName = _leader?.FindLeader(slimFaasInfo.Pods);
        var slimFaasNodes = slimFaasInfo.Pods.Select(p =>
        {
            bool local = string.Equals(p.Name, _activityTracker.NodeId, StringComparison.OrdinalIgnoreCase);
            return new SlimFaasNodeInfo(p.Name,
                p.Ready == true ? "Running" : (p.Started == true ? "Starting" : "Pending"),
                leaderName is null ? "Unknown" : p.Name == leaderName ? "Leader" : "Follower",
                p.ObservedLifecycle, p.Requests, local, local ? _batchMetrics?.Latest() : null);
        }).ToList();

        var projected = AdmissionDashboard.ForBrowser(functions, inventory, _admission);
        if (_leader?.ScalingFor(leaderName, _activityTracker.LiveSessionStartedAt) is { Count: > 0 } summaries)
        {
            for (int i = 0; i < projected.Length; i++)
            {
                var function = projected[i];
                // Peer decisions and local inventory arrive independently. A change can
                // legitimately arrive on either side of the replica update.
                if (function.PodType is nameof(PodType.Deployment) or nameof(PodType.StatefulSet) &&
                    summaries.TryGetValue(function.Name, out var summary) && summary is not null &&
                    (summary.Current == function.NumberRequested || summary.Target == function.NumberRequested))
                    projected[i] = function with { Scaling = summary };
            }
        }

        var payload = new StatusStreamPayload(
            Requests: TotalRequests(functions, slimFaasInfo.Pods, jobSnapshot.Jobs, jobSnapshot.Available),
            Functions: projected,
            Queues: queues,
            Jobs: jobSnapshot.Jobs,
            RecentActivity: includeRecentActivity
                ? _activityTracker.GetRecent().Where(item => includeDeadLetters || !item.Type.StartsWith("dead_letter", StringComparison.Ordinal))
                    .Select(StatusStreamPrivacy.ForBrowser).ToArray()
                : Array.Empty<NetworkActivityEvent>(),
            SlimFaasReplicas: slimFaasInfo.Replicas,
            SlimFaasNodes: slimFaasNodes,
            FrontEnabled: _slimFaasOptions.Value.EnableFront,
            FrontMessage: _slimFaasOptions.Value.EnableFront ? null : "SlimFaas front is disabled by configuration (SlimFaas:EnableFront=false).",
            LiveActivitySamplingRatio: _slimFaasOptions.Value.StatusStream.LiveEventSamplingRatio,
            MaxLiveEventsPerSecond: _slimFaasOptions.Value.StatusStream.MaxLiveEventsPerSecond,
            DeadLetters: includeDeadLetters && _deadLetters is not null ? (await _deadLetters.ReadAsync(ct).ConfigureAwait(false)).Summaries.Take(500).ToArray() : null,
            DeadLettersFrontEnabled: _deadLetters?.FrontEnabled == true,
            DeadLettersAccessible: includeDeadLetters);

        string json = JsonSerializer.Serialize(payload, StatusStreamSerializerContext.Default.StatusStreamPayload);
        return $"event: state\ndata: {json}\n\n";
    }

    internal static PodRequests TotalRequests(IReadOnlyList<FunctionStatusDetailed> functions, IList<PodInformation> nodes,
        IList<JobConfigurationStatus> jobs, bool jobsAvailable = true)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var total = jobsAvailable ? PodRequests.Empty : PodRequests.Unavailable;
        void AddPod(string key, string? lifecycle, PodRequests? requests)
        {
            if (!PodObservation.IsTerminal(lifecycle) && seen.Add(key))
                total = total.Add(requests ?? PodRequests.Unavailable);
        }
        foreach (var node in nodes) AddPod(node.Uid ?? node.Name, node.ObservedLifecycle, node.Requests);
        foreach (var function in functions)
        {
            if (function.PodType == nameof(PodType.WebSocket)) continue;
            foreach (var pod in function.Pods) AddPod(pod.Uid ?? pod.Name, pod.Lifecycle, pod.Requests);
        }
        foreach (var job in jobs)
        {
            foreach (var run in job.RunningJobs)
            {
                if (run.Requests is not null) total = total.Add(run.Requests);
                else if (!PodObservation.IsTerminal(run.Status)) total = total.Add(PodRequests.Unavailable);
            }
        }
        return total;
    }

    private async Task<IList<QueueInfo>> GetQueuesAsync(IReadOnlyList<FunctionStatusDetailed> functions, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var now = DateTimeOffset.UtcNow;
        var key = string.Join('\u001f', functions.Select(f => f.Name).OrderBy(name => name, StringComparer.Ordinal));
        var ttlMs = _slimFaasOptions.Value.StatusStream.QueueLengthsCacheMilliseconds;

        if (ttlMs > 0 && _cachedQueues is not null && key == _cachedQueuesKey && now < _queuesExpiresAt)
        {
            return _cachedQueues;
        }

        await _queuesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (ttlMs > 0 && _cachedQueues is not null && key == _cachedQueuesKey && now < _queuesExpiresAt)
            {
                return _cachedQueues;
            }

            var queues = new List<QueueInfo>(functions.Count);
            foreach (var fn in functions)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    long length = await _slimFaasQueue.CountElementAsync(fn.Name, QueueCountTypes).ConfigureAwait(false);
                    queues.Add(new QueueInfo(fn.Name, length));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogUnableToReadQueueLengthFor(ex, fn.Name);
                    queues.Add(new QueueInfo(fn.Name, 0));
                }
            }

            _cachedQueues = queues;
            _cachedQueuesKey = key;
            _queuesExpiresAt = ttlMs <= 0 ? DateTimeOffset.MinValue : now.AddMilliseconds(ttlMs);
            return queues;
        }
        finally
        {
            _queuesLock.Release();
        }
    }

    private async Task<JobSnapshot> GetJobsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (_jobConfiguration is null || _jobService is null)
        {
            return new JobSnapshot([]);
        }

        var now = DateTimeOffset.UtcNow;
        var ttlMs = _slimFaasOptions.Value.StatusStream.JobsCacheMilliseconds;
        if (ttlMs > 0 && _cachedJobs is not null && now < _jobsExpiresAt)
        {
            return _cachedJobs;
        }

        await _jobsLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (ttlMs > 0 && _cachedJobs is not null && now < _jobsExpiresAt)
            {
                return _cachedJobs;
            }

            try
            {
                _cachedJobs = new JobSnapshot(await JobStatusEndpoints.BuildJobStatusesAsync(
                    _jobConfiguration,
                    _jobService,
                    _scheduleJobService,
                    _jobQueue).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogUnableToBuildJobsSnapshotFor(ex);
                _cachedJobs = new JobSnapshot([], Available: false);
            }

            _jobsExpiresAt = ttlMs <= 0 ? DateTimeOffset.MinValue : now.AddMilliseconds(ttlMs);
            return _cachedJobs;
        }
        finally
        {
            _jobsLock.Release();
        }
    }
}
