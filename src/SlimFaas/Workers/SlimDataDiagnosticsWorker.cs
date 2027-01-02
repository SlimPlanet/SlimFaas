using System.Diagnostics;
using System.Runtime.ExceptionServices;
using DotNext.Net.Cluster.Consensus.Raft;
using DotNext.Net.Cluster.Consensus.Raft.StateMachine;
using DotNext.Threading;
using SlimData;
using SlimFaas.Database;

using System.Globalization;
namespace SlimFaas.Workers;

public sealed class SlimDataDiagnosticsWorker(
    SlimPersistentState persistentState,
    IRaftCluster cluster,
    SlimDataCommandBatchCoordinator commandBatchCoordinator,
    RaftAppendEntriesCommitIndexGuard appendEntriesCommitIndexGuard,
    ISlimDataProtocolCompatibility protocolCompatibility,
    IDatabaseService databaseService,
    DynamicGaugeService gauges,
    ILogger<SlimDataDiagnosticsWorker> logger,
    SlimDataBatchMetrics? batchMetrics = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private const int RecoveryClearSamplesRequired = 2;
    private static readonly string ProgressStallDescription =
        $"Whether local WAL entries remain unapplied with no applied-index progress for at least {SlimDataProgressTracker.StallThresholdSeconds} seconds";
    private static readonly (SlimDataSnapshotTrigger Trigger, IReadOnlyDictionary<string, string> Labels)[]
        SnapshotTriggerMetrics =
        [
            (SlimDataSnapshotTrigger.Entries, new Dictionary<string, string> { ["cause"] = "entries" }),
            (SlimDataSnapshotTrigger.Bytes, new Dictionary<string, string> { ["cause"] = "bytes" }),
            (SlimDataSnapshotTrigger.Incompatible, new Dictionary<string, string> { ["cause"] = "incompatible" })
        ];
    private static readonly IReadOnlyDictionary<string, string> WalRecoveryLabels =
        new Dictionary<string, string> { ["mode"] = "wal" };
    private static readonly IReadOnlyDictionary<string, string> SnapshotRecoveryLabels =
        new Dictionary<string, string> { ["mode"] = "restoring" };
    private static readonly IReadOnlyDictionary<string, string> UnknownRecoveryLabels =
        new Dictionary<string, string> { ["mode"] = "unknown" };
    private long _previousLastLogIndex = -1;
    private long _previousAppliedLogIndex = -1;
    private long _previousSampleTimestamp;
    private long _recoveryStartedTimestamp;
    private int _recoveryClearSamples;
    private readonly SlimDataProgressTracker _progressTracker = new();
    private readonly SlimDataAvailabilityTracker _availabilityTracker = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckWalHealthAsync(stoppingToken).ConfigureAwait(false);
                RecordMetrics();
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (GetTerminalWalFailure(ex) is Exception failure)
            {
                // DotNext marks its WAL terminal after a failed background
                // flush or application. That instance cannot resume after space returns.
                // Let the host stop and its supervisor restart retained storage.
                logger.LogTerminalSlimDataWalFailure(failure);
                ExceptionDispatchInfo.Throw(failure);
            }
            catch (Exception ex)
            {
                logger.LogUnableToRecordSlimDataDiagnostics(ex);
                await Task.Delay(Interval, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private static Exception? GetTerminalWalFailure(Exception exception) => exception switch
    {
        UnreachableException or WriteAheadLog.InternalException => exception,
        // DotNext can interrupt an apply waiter with the background WAL failure as its reason.
        PendingTaskInterruptedException { Reason: WriteAheadLog.InternalException failure } => failure,
        _ => null
    };

    private async Task CheckWalHealthAsync(CancellationToken stoppingToken)
    {
        // Index getters are atomic reads and do not expose DotNext's terminal
        // background error. This read-only wait checks it even at index zero.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            IPersistentState wal = cluster.AuditTrail;
            await wal.WaitForApplyAsync(wal.LastCommittedEntryIndex, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // Normal follower catch-up may exceed this diagnostics budget.
        }
    }

    private void RecordMetrics()
    {
        using var process = Process.GetCurrentProcess();
        gauges.SetGaugeValue("slimdata_process_working_set_bytes", process.WorkingSet64,
            "SlimData process working set in bytes");
        gauges.SetGaugeValue("slimdata_process_private_memory_bytes", process.PrivateMemorySize64,
            "SlimData process private memory in bytes");
        gauges.SetGaugeValue("slimdata_process_managed_heap_bytes", GC.GetTotalMemory(forceFullCollection: false),
            "SlimData managed heap in bytes");
        gauges.SetGaugeValue("slimdata_process_allocated_bytes_total", GC.GetTotalAllocatedBytes(),
            "Approximate cumulative managed allocations in this process");
        gauges.SetGaugeValue("slimdata_process_gc_pause_seconds_total", GC.GetTotalPauseDuration().TotalSeconds,
            "Cumulative managed GC pause duration for this node");
        double cpuSeconds = process.TotalProcessorTime.TotalSeconds;

        var state = persistentState.GetStateMetrics();
        gauges.SetGaugeValue("slimdata_state_payload_bytes", state.PayloadBytes,
            "Bytes retained by values in the SlimData state");
        gauges.SetGaugeValue("slimdata_state_key_values", state.KeyValues,
            "Number of key/value entries in SlimData");
        gauges.SetGaugeValue("slimdata_state_hashset_items", state.HashsetItems,
            "Number of hashset items in SlimData");
        gauges.SetGaugeValue("slimdata_state_queue_items", state.QueueItems,
            "Number of queue items in SlimData");
        long ageNow = DateTime.UtcNow.Ticks;
        long oldest = ageNow;
        foreach (var queue in persistentState.CaptureSnapshot().Indexes.Values)
        {
            if (queue.Items.FirstOrDefault() is { InsertTimeStamp: > 0 } head)
                oldest = Math.Min(oldest, head.InsertTimeStamp);
        }
        gauges.SetGaugeValue("slimdata_state_queue_head_age_seconds", (ageNow - oldest) / (double)TimeSpan.TicksPerSecond,
            "Age of the oldest FIFO head in this replica");

        gauges.SetGaugeValue("slimdata_snapshot_in_progress", persistentState.IsSnapshotting ? 1 : 0,
            "Whether a SlimData snapshot is being persisted");
        gauges.SetGaugeValue("slimdata_snapshot_restore_in_progress", persistentState.IsRestoring ? 1 : 0,
            "Whether a SlimData snapshot is being restored");
        gauges.SetGaugeValue("slimdata_snapshot_last_size_bytes", persistentState.LastSnapshotSizeBytes,
            "Size in bytes of the latest SlimData snapshot or its payload");
        gauges.SetGaugeValue("slimdata_snapshot_last_duration_milliseconds", persistentState.LastSnapshotDurationMilliseconds,
            "Duration of the latest SlimData snapshot operation");
        var path = persistentState.SnapshotPath;
        gauges.SetGaugeValue("slimdata_process_id", process.Id, "Current SlimData process ID");
        gauges.SetGaugeValue("slimdata_snapshot_mode", path.Mode, "0 full, 1 overlapping full, 2 incremental, 3 sequential blocks, 4 adaptive Local benchmark");
        gauges.SetGaugeValue("slimdata_snapshot_written_blocks_total", persistentState.BlocksWritten,
            "Queue blocks written in published snapshots, excluding skipped ranges");
        gauges.SetGaugeValue("slimdata_snapshot_overlap_entries_total", path.Overlap, "Raft entries applied while a writer was active");
        gauges.SetGaugeValue("slimdata_snapshot_waits_total", path.Waits, "Joins with an incomplete snapshot writer");
        gauges.SetGaugeValue("slimdata_snapshot_block_writers_total", path.Blocks, "Local snapshots using queue blocks");
        gauges.SetGaugeValue("slimdata_snapshot_clone_attempts_total", path.Attempts, "Local snapshot clone attempts");
        gauges.SetGaugeValue("slimdata_snapshot_clones_total", path.Clones, "Successful local snapshot clones");
        gauges.SetGaugeValue("slimdata_snapshot_compared_bytes_total", path.Compared, "Queue block bytes submitted to equality comparison");
        var totals = persistentState.SnapshotTotals;
        gauges.SetGaugeValue("slimdata_snapshot_capture_seconds_total", totals.Capture / (double)TimeSpan.TicksPerSecond,
            "Time spent capturing immutable state for local snapshots");
        gauges.SetGaugeValue("slimdata_snapshot_serialize_seconds_total", totals.Serialize / (double)TimeSpan.TicksPerSecond,
            "Time spent encoding local snapshots including buffered writes");
        gauges.SetGaugeValue("slimdata_snapshot_flush_seconds_total", totals.Flush / (double)TimeSpan.TicksPerSecond,
            "Time spent truncating and flushing local snapshots to disk");
        gauges.SetGaugeValue("slimdata_snapshot_publish_seconds_total", totals.Publish / (double)TimeSpan.TicksPerSecond,
            "Time spent renaming and publishing local snapshots");
        gauges.SetGaugeValue("slimdata_snapshot_wait_seconds_total", totals.Wait / (double)TimeSpan.TicksPerSecond,
            "Time spent waiting for the previous snapshot writer");
        gauges.SetGaugeValue("slimdata_snapshot_restore_seconds_total", totals.Restore / (double)TimeSpan.TicksPerSecond,
            "Time spent decoding and installing local startup snapshots");
        gauges.SetGaugeValue("slimdata_snapshot_published_bytes_total", totals.Bytes,
            "Cumulative logical size of published local snapshots");
        gauges.SetGaugeValue("slimdata_snapshot_reused_bytes_total", totals.Reused,
            "Bytes matched and skipped on private copy-on-write snapshots");
        gauges.SetGaugeValue("slimdata_snapshot_published_total", totals.Count, "Published local snapshot count");
        gauges.SetGaugeValue("slimdata_wal_bytes_since_snapshot", persistentState.WalBytesSinceSnapshot,
            "Bytes of applied SlimData WAL entries accumulated since the latest snapshot request or restore");

        foreach (var (trigger, labels) in SnapshotTriggerMetrics)
        {
            gauges.SetGaugeValue(
                "slimdata_snapshot_last_trigger",
                persistentState.LastSnapshotTrigger == trigger ? 1 : 0,
                "Cause of the latest SlimData snapshot request in this process",
                labels);
        }

        foreach (var skipped in persistentState.GetSkippedCommandMetrics())
        {
            var labels = new Dictionary<string, string>
            {
                ["command_id"] = skipped.CommandId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            gauges.SetGaugeValue("slimdata_raft_skipped_command_total", skipped.Count,
                "Number of incompatible Raft commands skipped by command ID", labels);
        }

        var safety = persistentState.GetRaftSafetyMetrics();
        gauges.SetGaugeValue("slimdata_raft_command_size_violation_total", safety.SizeViolations,
            "Number of skipped Raft commands violating a size limit");
        gauges.SetGaugeValue("slimdata_raft_command_format_violation_total", safety.FormatViolations,
            "Number of skipped Raft commands violating the binary format");
        gauges.SetGaugeValue("slimdata_raft_last_skipped_index", safety.LastSkippedIndex,
            "Raft index of the latest skipped command, or -1 when none was skipped");
        gauges.SetGaugeValue("slimdata_raft_last_skipped_term", safety.LastSkippedTerm,
            "Raft term of the latest skipped command, or -1 when none was skipped");
        gauges.SetGaugeValue("slimdata_raft_last_skipped_command_id", safety.LastSkippedCommandId,
            "Command ID of the latest skipped command, or -1 when unavailable");
        gauges.SetGaugeValue("slimdata_raft_last_skipped_length_bytes", safety.LastSkippedLength,
            "Declared length of the latest skipped command, or -1 when unavailable");

        long lastLogIndex = cluster.AuditTrail.LastEntryIndex;
        long committedLogIndex = cluster.AuditTrail.LastCommittedEntryIndex;
        long term = cluster.AuditTrail.Term;
        DotNext.Net.Cluster.IClusterMember? leader = cluster.Leader;
        SlimDataCommandBatchCoordinatorStatistics commandBatch = commandBatchCoordinator.GetStatistics();
        gauges.SetGaugeValue("slimdata_raft_last_log_index", lastLogIndex,
            "Last Raft WAL entry index");
        gauges.SetGaugeValue("slimdata_raft_committed_log_index", committedLogIndex,
            "Last committed Raft WAL entry index");
        gauges.SetGaugeValue(
            "slimdata_raft_commit_index_clamped_total",
            appendEntriesCommitIndexGuard.ClampedRequests,
            "Number of incoming Raft AppendEntries requests whose commit index was bounded to the last transmitted entry");
        var hasAppliedLogIndex = cluster.AuditTrail is WriteAheadLog;
        var appliedLogIndex = hasAppliedLogIndex
            ? ((WriteAheadLog)cluster.AuditTrail).LastAppliedIndex
            : lastLogIndex;
        gauges.SetGaugeValue("slimdata_raft_applied_log_index", appliedLogIndex,
            "Last applied Raft WAL entry index");
        var localApplyLag = SlimDataRecoveryMetricCalculator.CalculateLocalApplyLag(lastLogIndex, appliedLogIndex);
        gauges.SetGaugeValue("slimdata_raft_local_apply_lag", localApplyLag,
            "Number of local Raft WAL entries not yet applied; this is not leader/follower replication lag");

        long now = Stopwatch.GetTimestamp();
        bool logRewound = _previousSampleTimestamp != 0 && lastLogIndex < _previousLastLogIndex;
        bool progressChanged = _progressTracker.Observe(lastLogIndex,
            hasAppliedLogIndex ? appliedLogIndex : null, _previousAppliedLogIndex, logRewound, now);
        gauges.SetGaugeValue("slimdata_raft_progress_stalled", _progressTracker.IsStalled ? 1 : 0,
            ProgressStallDescription);
        if (progressChanged)
        {
            if (_progressTracker.IsStalled)
            {
                logger.LogRaftProgressStalled(SlimDataProgressTracker.StallThresholdSeconds, leader?.EndPoint, term,
                    lastLogIndex, committedLogIndex, appliedLogIndex,
                    commandBatch.QueueRequests, persistentState.IsSnapshotting, persistentState.IsRestoring);
            }
            else
            {
                logger.LogRaftProgressStallCleared(leader?.EndPoint, term,
                    lastLogIndex, committedLogIndex,
                    hasAppliedLogIndex ? appliedLogIndex : null);
            }
        }

        if (_previousSampleTimestamp != 0 && !logRewound)
        {
            var elapsedSeconds = (now - _previousSampleTimestamp) / (double)Stopwatch.Frequency;
            if (elapsedSeconds > 0)
            {
                var walGenerationRate = SlimDataRecoveryMetricCalculator.CalculateRate(
                    lastLogIndex, _previousLastLogIndex, elapsedSeconds);
                var catchUpRate = hasAppliedLogIndex
                    ? SlimDataRecoveryMetricCalculator.CalculateRate(
                        appliedLogIndex, _previousAppliedLogIndex, elapsedSeconds)
                    : 0;
                gauges.SetGaugeValue("slimdata_raft_wal_generation_rate", walGenerationRate,
                    "Raft WAL entries generated per second");
                gauges.SetGaugeValue("slimdata_raft_catch_up_rate", catchUpRate,
                    "Raft WAL entries applied per second");
                gauges.SetGaugeValue(
                    "slimdata_raft_catch_up_cannot_converge",
                    hasAppliedLogIndex && localApplyLag > 0 &&
                    SlimDataRecoveryMetricCalculator.CannotConverge(walGenerationRate, catchUpRate) ? 1 : 0,
                    "Whether local Raft catch-up is currently slower than WAL generation");
            }
        }
        else
        {
            gauges.SetGaugeValue("slimdata_raft_wal_generation_rate", 0,
                "Raft WAL entries generated per second");
            gauges.SetGaugeValue("slimdata_raft_catch_up_rate", 0,
                "Raft WAL entries applied per second");
            gauges.SetGaugeValue("slimdata_raft_catch_up_cannot_converge", 0,
                "Whether local Raft catch-up is currently slower than WAL generation");
        }

        _previousLastLogIndex = lastLogIndex;
        _previousAppliedLogIndex = appliedLogIndex;
        _previousSampleTimestamp = now;

        var isLeader = !cluster.LeadershipToken.IsCancellationRequested;
        var recoveryMode = SlimDataRecoveryMetricCalculator.GetMode(
            hasAppliedLogIndex && !isLeader, localApplyLag, persistentState.IsRestoring);
        var recovering = recoveryMode is "wal" or "restoring";
        SlimDataRecoveryMetricCalculator.UpdateRecoveryState(
            recovering ? recoveryMode : "unknown",
            now,
            ref _recoveryStartedTimestamp,
            ref _recoveryClearSamples);

        gauges.SetGaugeValue("slimdata_raft_recovery_mode",
            recoveryMode is "wal" ? 1 : 0,
            "Current SlimData Raft recovery mode", WalRecoveryLabels);
        gauges.SetGaugeValue("slimdata_raft_recovery_mode",
            recoveryMode is "restoring" ? 1 : 0,
            "Current SlimData Raft recovery mode", SnapshotRecoveryLabels);
        gauges.SetGaugeValue("slimdata_raft_recovery_mode",
            recoveryMode is "unknown" ? 1 : 0,
            "Current SlimData Raft recovery mode", UnknownRecoveryLabels);

        gauges.SetGaugeValue(
            "slimdata_raft_recovery_duration_seconds",
            _recoveryStartedTimestamp == 0
                ? 0
                : (now - _recoveryStartedTimestamp) / (double)Stopwatch.Frequency,
            "Duration of the current SlimData Raft recovery");

        var hasConsensus = !cluster.ConsensusToken.IsCancellationRequested;
        SlimDataAvailabilityTracker.AvailabilityChange availabilityChange =
            _availabilityTracker.Observe(leader is not null, hasConsensus);
        gauges.SetGaugeValue("slimdata_raft_has_leader", leader is not null ? 1 : 0,
            "Whether this node currently knows a Raft leader");
        gauges.SetGaugeValue("slimdata_raft_consensus_unavailable_duration_seconds",
            _availabilityTracker.UnavailableSeconds,
            "Seconds without a known Raft leader or consensus, measured locally with a monotonic clock");
        if (availabilityChange == SlimDataAvailabilityTracker.AvailabilityChange.Unavailable)
        {
            logger.LogRaftConsensusUnavailable(leader?.EndPoint, hasConsensus,
                _availabilityTracker.UnavailableSeconds, term, lastLogIndex,
                committedLogIndex, hasAppliedLogIndex ? appliedLogIndex : null);
        }
        else if (availabilityChange == SlimDataAvailabilityTracker.AvailabilityChange.Recovered)
        {
            logger.LogRaftConsensusRecovered(leader?.EndPoint, term, lastLogIndex,
                committedLogIndex, hasAppliedLogIndex ? appliedLogIndex : null);
        }

        var hasLease = cluster.TryGetLeaseToken(out var leaseToken) && !leaseToken.IsCancellationRequested;
        gauges.SetGaugeValue("slimdata_raft_has_consensus", hasConsensus ? 1 : 0,
            "Whether this node currently sees Raft consensus");
        gauges.SetGaugeValue("slimdata_raft_has_leader_lease", hasLease ? 1 : 0,
            "Whether this node owns a valid Raft leader lease");
        gauges.SetGaugeValue("slimdata_raft_protocol_compatible", protocolCompatibility.IsCompatible ? 1 : 0,
            "Whether the local node and current Raft leader use the same SlimData command protocol");
        gauges.SetGaugeValue("slimdata_raft_member_count", cluster.Members.Count,
            "Number of remote members in the local Raft configuration");

        if (databaseService is SlimDataService service)
        {
            var queues = service.BatchQueueStatistics;
            var batch = SlimDataBatchSummary.From(service.BatchMode, service.LowLoadFastPathEnabled,
                service.BatchLoadSnapshot, queues);
            batchMetrics?.Publish(batch);
            var batchModeLabels = new Dictionary<string, string>
            {
                ["mode"] = batch.Mode
            };
            gauges.SetGaugeValue("slimdata_batch_mode", 1,
                "Configured local SlimData batch queue topology", batchModeLabels);
            gauges.SetGaugeValue("slimdata_batch_partition_count", batch.PartitionCount,
                "Number of local SlimData mutation batch queues");
            gauges.SetGaugeValue(
                "slimdata_batch_low_load_fast_path_enabled",
                batch.FastPathEnabled ? 1 : 0,
                "Whether zero-delay local batching is enabled under low load");
            gauges.SetGaugeValue(
                "slimdata_batch_queue_low_latency_enabled",
                service.QueueLowLatencyEnabled ? 1 : 0,
                "Whether queue-critical mutations can interrupt the local adaptive batching cooldown");
            gauges.SetGaugeValue(
                "slimdata_batch_queue_max_wait_milliseconds",
                service.QueueMutationMaxWait.TotalMilliseconds,
                "Configured maximum local wait for queue-critical mutations");

            gauges.SetGaugeValue("slimdata_batch_local_requests_per_second", batch.RequestsPerSecond,
                "Local mutation request rate measured over a rolling five-second window");
            gauges.SetGaugeValue(
                "slimdata_batch_low_load_fast_path_active",
                batch.FastPathActive ? 1 : 0,
                "Whether zero-delay local batching is currently active");
            gauges.SetGaugeValue(
                "slimdata_batch_local_delay_milliseconds",
                batch.DelayMs,
                "Current local cooldown between mutation batches");
            gauges.SetGaugeValue(
                "slimdata_batch_local_coalesce_milliseconds",
                batch.CoalesceMs,
                "Current local mutation coalescence window");

            foreach (var queue in queues)
            {
                var labels = new Dictionary<string, string> { ["kind"] = queue.Kind };
                gauges.SetGaugeValue("slimdata_batch_queue_items", queue.Items,
                    "Number of items waiting in an adaptive batch queue", labels);
                gauges.SetGaugeValue("slimdata_batch_queue_bytes", queue.Bytes,
                    "Estimated bytes waiting in an adaptive batch queue", labels);
                gauges.SetGaugeValue("slimdata_batch_latency_sensitive_operations_total",
                    queue.LatencySensitiveOperations,
                    "Queue-critical operations submitted to an adaptive batch queue", labels);
                gauges.SetGaugeValue("slimdata_batch_forced_flush_total", queue.ForcedFlushes,
                    "Adaptive batches flushed because a queue-critical deadline expired", labels);
                gauges.SetGaugeValue("slimdata_batch_last_latency_sensitive_wait_milliseconds",
                    queue.LastLatencySensitiveWaitMilliseconds,
                    "Local batch wait of the latest queue-critical operation", labels);
            }

        }

        gauges.SetGaugeValue("slimdata_command_batch_queue_requests", commandBatch.QueueRequests,
            "Number of producer batches waiting in the centralized leader queue");
        gauges.SetGaugeValue("slimdata_command_batch_queue_bytes", commandBatch.QueueBytes,
            "Estimated producer batch bytes waiting in the centralized leader queue");
        gauges.SetGaugeValue("slimdata_command_batch_raft_total", commandBatch.RaftBatches,
            "Number of composite RAFT entries produced by the centralized batch coordinator");
        gauges.SetGaugeValue("slimdata_command_batch_producer_total", commandBatch.ProducerBatches,
            "Number of producer batches included in composite RAFT entries");
        gauges.SetGaugeValue("slimdata_command_batch_operations_total", commandBatch.Operations,
            "Number of mutations included in composite RAFT entries");
        gauges.SetGaugeValue("slimdata_command_batch_duplicates_total", commandBatch.Duplicates,
            "Number of duplicate producer batches served from durable deduplication state");
        gauges.SetGaugeValue("slimdata_command_batch_sequence_gaps_total", commandBatch.SequenceGaps,
            "Number of rejected producer sequence gaps");
        gauges.SetGaugeValue("slimdata_command_batch_last_raft_latency_milliseconds",
            commandBatch.LastRaftLatencyMilliseconds,
            "Commit and local apply latency of the latest composite RAFT batch");
        gauges.SetGaugeValue("slimdata_command_batch_last_max_queue_wait_milliseconds",
            commandBatch.LastMaxQueueWaitMilliseconds,
            "Maximum leader queue wait of a producer request in the latest composite RAFT batch");
        gauges.SetGaugeValue("slimdata_command_batch_last_producer_batches",
            commandBatch.LastProducerBatchCount,
            "Producer batch count in the latest composite RAFT entry");
        gauges.SetGaugeValue("slimdata_command_batch_last_operations",
            commandBatch.LastOperationCount,
            "Mutation count in the latest composite RAFT entry");
        gauges.SetGaugeValue("slimdata_command_batch_last_payload_bytes",
            commandBatch.LastPayloadBytes,
            "Estimated HTTP payload bytes included in the latest composite RAFT entry");

        // Resource monitors use a change in diagnostic CPU as the refresh marker.
        // Publish it only after the queue and Raft gauges for this tick are visible.
        gauges.SetGaugeValue("slimdata_process_cpu_seconds_total", cpuSeconds,
            "Total CPU time consumed by the SlimData process in seconds");
        RecordCgroupMemory();
    }

    internal static class SlimDataRecoveryMetricCalculator
    {
        internal static long CalculateLocalApplyLag(long lastLogIndex, long appliedLogIndex)
            => Math.Max(0, lastLogIndex - appliedLogIndex);

        internal static double CalculateRate(long currentIndex, long previousIndex, double elapsedSeconds)
            => elapsedSeconds > 0
                ? Math.Max(0, currentIndex - previousIndex) / elapsedSeconds
                : 0;

        internal static bool CannotConverge(double walGenerationRate, double catchUpRate)
            => walGenerationRate > catchUpRate;

        internal static string GetMode(bool isFollower, long localApplyLag, bool isRestoring)
            => isFollower && localApplyLag > 0
                ? isRestoring ? "restoring" : "wal"
                : "unknown";

        internal static void UpdateRecoveryState(
            string mode,
            long now,
            ref long startedTimestamp,
            ref int clearSamples)
        {
            if (mode is "wal" or "restoring")
            {
                if (startedTimestamp == 0)
                    startedTimestamp = now;

                clearSamples = 0;
            }
            else if (startedTimestamp != 0 &&
                     ++clearSamples >= RecoveryClearSamplesRequired)
            {
                startedTimestamp = 0;
                clearSamples = 0;
            }
        }
    }

    private void RecordCgroupMemory()
    {
        const string currentPath = "/sys/fs/cgroup/memory.current";
        if (File.Exists(currentPath) && long.TryParse(File.ReadAllText(currentPath).Trim(), out var current))
            gauges.SetGaugeValue("slimdata_cgroup_memory_current_bytes", current,
                "Current cgroup memory usage in bytes");

        const string statisticsPath = "/sys/fs/cgroup/memory.stat";
        if (!File.Exists(statisticsPath))
            return;

        foreach (var line in File.ReadLines(statisticsPath))
        {
            var separator = line.IndexOf(' ', StringComparison.Ordinal);
            if (separator <= 0 || !long.TryParse(line.AsSpan(separator + 1), out var value))
                continue;

            var name = line[..separator];
            if (name is "anon" or "file" or "shmem")
            {
                gauges.SetGaugeValue($"slimdata_cgroup_memory_{name}_bytes", value,
                    $"Cgroup {name} memory in bytes");
            }
        }
    }
}
