using Prometheus;

namespace SlimFaas;

internal sealed partial class AsyncAdmissionGate
{
    internal static readonly object ContextKey = new();
    private static readonly Gauge FileBytes = Metrics.CreateGauge("slimfaas_async_admission_file_bytes",
        "Logical bytes on this instance, by state.", new GaugeConfiguration { LabelNames = ["state"] });
    private readonly Dictionary<string, long> _reserved = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _retained = new(StringComparer.Ordinal);
    private HashSet<string>? _changedDuringScan = new(StringComparer.Ordinal);
    private long _reservedBytes;
    private long _retainedBytes;
    private long _free;
    private long? _sample;
    private string? _pausedBy;

    internal (long Retained, long Reserved) FileUsage
    {
        get { lock (_gate) return (_retainedBytes, _reservedBytes); }
    }

    internal void BodyChanged(string id, long? length)
    {
        if (!DataFileKeys.IsInternalElementId(id)) return;
        lock (_gate)
        {
            _changedDuringScan?.Add(id);
            if (_retained.Remove(id, out long previous)) _retainedBytes -= previous;
            if (length.HasValue)
            {
                ClearReservation(id);
                _retained.Add(id, length.Value);
                _retainedBytes += length.Value;
                // Account conservatively until the next free-space sample.
                _free -= Math.Min(_free, Math.Max(0, length.Value - previous));
                ObserveExcess("file_bytes", _retainedBytes, Options.MaxFileBytes);
            }
        }
    }

    internal void ExistingBody(string id, long length)
    {
        if (!DataFileKeys.IsInternalElementId(id)) return;
        lock (_gate)
        {
            if (_changedDuringScan?.Contains(id) == false && _retained.TryAdd(id, length))
                _retainedBytes += length;
        }
    }

    internal void StorageSample(long? free)
    {
        lock (_gate)
        {
            if (!free.HasValue)
            {
                _sample = null;
                Age.WithLabels("storage").Set(-1);
                return;
            }
            _changedDuringScan = null;
            _sample = clock.GetTimestamp();
            _free = free.Value;
            FileBytes.WithLabels("retained").Set(_retainedBytes);
            FileBytes.WithLabels("reserved").Set(_reservedBytes);
            FileBytes.WithLabels("available").Set(_free);
            ObserveExcess("file_bytes", _retainedBytes, Options.MaxFileBytes);
            ResumeFiles();
        }
    }

    private void ResumeFiles()
    {
        if (_pausedBy is null) return;
        long minimum = Options.MinFreeDiskBytes;
        long available = _free - _reservedBytes;
        // A budget that never tripped must not prevent recovery. The next reservation
        // still checks both high watermarks before allowing any write.
        bool recovered = _pausedBy == "file_bytes"
            ? _retainedBytes <= Low(Options.MaxFileBytes) - _reservedBytes
            : available >= minimum && available - minimum >= minimum - Low(minimum);
        if (recovered)
        {
            _pausedBy = null;
            Paused.WithLabels("files").Set(0);
            Resumed.WithLabels("files").Inc();
        }
    }

    private string Reserve(long bytes)
    {
        RequireFresh(_observed, "raft");
        RequireFresh(_sample, "storage");
        ResumeFiles();
        if (_pausedBy is { } paused) Reject(paused);

        long high = Options.MaxFileBytes;
        long available = _free - _reservedBytes;
        string? refusal = null;
        if (high > 0 && (bytes > high - _retainedBytes || _reservedBytes > high - _retainedBytes - bytes))
            refusal = "file_bytes";
        else if (Options.MinFreeDiskBytes > 0 &&
                 (available < Options.MinFreeDiskBytes || bytes > available - Options.MinFreeDiskBytes))
            refusal = "free_space";
        if (refusal is not null)
        {
            _pausedBy = refusal;
            Paused.WithLabels("files").Set(1);
            Reject(refusal);
        }

        string id = DataFileKeys.CreateInternalOffloadId();
        _reserved.Add(id, bytes);
        _reservedBytes += bytes;
        return id;
    }

    private void ClearReservation(string id)
    {
        if (_reserved.Remove(id, out long size)) _reservedBytes -= size;
    }

    internal sealed partial class Lease
    {
        private string? _fileId;

        internal string ReserveFile(long bytes)
        {
            lock (owner._gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _fileId ??= owner.Reserve(bytes);
            }
        }

        private void ReleaseFile()
        {
            if (_fileId is not null) owner.ClearReservation(_fileId);
        }
    }
}
