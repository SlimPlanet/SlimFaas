using Prometheus;
using SlimData;
using SlimFaas.Options;

namespace SlimFaas;

internal sealed class AsyncAdmissionRejectedException : Exception
{
    public AsyncAdmissionRejectedException() { }
    public AsyncAdmissionRejectedException(string message) : base(message) { }
    public AsyncAdmissionRejectedException(string message, Exception innerException) : base(message, innerException) { }
}

// Decisions apply only to new public async submissions. Never run this policy in Apply or on the batch transport.
internal sealed partial class AsyncAdmissionGate(
    AsyncAdmissionOptions options, Func<string, (int Count, long Bytes)> readQueue, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Pending> _queues = new(StringComparer.Ordinal);
    private long? _observed;
    private volatile bool _started;

    // Avoid a successful first readiness probe before the monitor has ever seen Raft catch up.
    // Once started, pressure and stale storage cannot take callbacks or other endpoints out of service.
    internal bool Started => _started;
    private static readonly Counter Refused = Metrics.CreateCounter("slimfaas_async_admission_refused_total",
        "Public submissions refused before publication.", new CounterConfiguration { LabelNames = ["reason"] });
    private static readonly Counter Resumed = Metrics.CreateCounter("slimfaas_async_admission_resumed_total",
        "Local budgets reopened after pressure.", new CounterConfiguration { LabelNames = ["budget"] });
    private static readonly Gauge Paused = Metrics.CreateGauge("slimfaas_async_admission_paused",
        "Local budgets currently paused.", new GaugeConfiguration { LabelNames = ["budget"] });
    private static readonly Gauge Overrun = Metrics.CreateGauge("slimfaas_async_admission_peak_excess",
        "Largest observed excess since startup, in the unit of the budget.",
        new GaugeConfiguration { LabelNames = ["budget"] });
    private static readonly Gauge Age = Metrics.CreateGauge("slimfaas_async_admission_view_age_seconds",
        "Age of last usable local view, or -1 during startup or loss of readiness.",
        new GaugeConfiguration { LabelNames = ["view"] });

    private sealed class Pending
    {
        internal int Count;
        internal long Bytes;
        internal string? PausedBy;
    }

    internal void Observe(bool ready, bool caughtUp)
    {
        lock (_gate)
        {
            if (!ready) _observed = null;
            else if (caughtUp)
            {
                _observed = clock.GetTimestamp();
                _started = true;
            }
            foreach (var (function, pending) in _queues)
            {
                if (ready) Refresh(function, pending);
                if (pending is { Count: 0, PausedBy: null }) _queues.Remove(function);
            }
        }
    }

    private double AgeSeconds(long? stamp) => stamp.HasValue ? clock.GetElapsedTime(stamp.Value).TotalSeconds : -1;

    internal void PublishAge()
    {
        lock (_gate)
        {
            Age.WithLabels("raft").Set(AgeSeconds(_observed));
            if (Options.FilesEnabled) Age.WithLabels("storage").Set(AgeSeconds(_sample));
        }
    }

    private void RequireFresh(long? stamp, string view)
    {
        if (AgeSeconds(stamp) is >= 0 and <= 5) return;
        Age.WithLabels(view).Set(AgeSeconds(stamp));
        Refused.WithLabels(view).Inc();
        throw new SlimDataUnavailableException("The async admission view is unavailable.");
    }

    private static void Reject(string reason)
    {
        Refused.WithLabels(reason).Inc();
        throw new AsyncAdmissionRejectedException();
    }

    private long Low(long high) => high / 100 * options.ResumePercent + high % 100 * options.ResumePercent / 100;

    private static void ObserveExcess(string budget, long value, long high)
    {
        if (high > 0 && value > high) Overrun.WithLabels(budget).IncTo(value - high);
    }

    private (long Count, long Bytes) Refresh(string function, Pending pending)
    {
        var current = readQueue(function);
        ObserveExcess("messages", current.Count, options.MaxQueueMessages);
        ObserveExcess("queue_bytes", current.Bytes, options.MaxQueueBytes);
        long count = (long)current.Count + pending.Count;
        long bytes = current.Bytes > long.MaxValue - pending.Bytes ? long.MaxValue : current.Bytes + pending.Bytes;
        if (pending.PausedBy is not null &&
            (options.MaxQueueMessages == 0 || count <= Low(options.MaxQueueMessages)) &&
            (options.MaxQueueBytes == 0 || bytes <= Low(options.MaxQueueBytes)))
        {
            Paused.WithLabels("queue").Dec();
            Resumed.WithLabels("queue").Inc();
            pending.PausedBy = null;
        }
        return (count, bytes);
    }

    private void Check(string function, Pending pending, long extra, bool newMessage)
    {
        RequireFresh(_observed, "raft");
        var (count, bytes) = Refresh(function, pending);
        if (newMessage && pending.PausedBy is { } reason) Reject(reason);
        string? refusal = null;
        if (newMessage && options.MaxQueueMessages > 0 && count >= options.MaxQueueMessages)
            refusal = "messages";
        else if (options.MaxQueueBytes > 0 && (bytes >= options.MaxQueueBytes || extra > options.MaxQueueBytes - bytes))
            refusal = "queue_bytes";
        if (refusal is null) return;
        // A single oversized request must not lock out smaller submissions on an empty queue.
        if (pending.PausedBy is null && (refusal == "messages" || bytes > Low(options.MaxQueueBytes)))
        {
            pending.PausedBy = refusal;
            Paused.WithLabels("queue").Inc();
        }
        Reject(refusal);
    }

    internal Lease Begin(string function, long inlineBytes)
    {
        lock (_gate)
        {
            if (options.QueueEnabled)
            {
                if (!_queues.TryGetValue(function, out var pending))
                    _queues.Add(function, pending = new Pending());
                Check(function, pending, inlineBytes, true);
                pending.Count++;
                pending.Bytes += inlineBytes;
            }
            return new Lease(this, function, inlineBytes);
        }
    }

    internal sealed partial class Lease(AsyncAdmissionGate owner, string function, long bytes) : IDisposable
    {
        private bool _disposed;
        private long _bytes = bytes;

        // Only inline bodies may still be refused here. Files can already have committed metadata.
        internal void SizeInline(int length)
        {
            if (owner.Options.MaxQueueBytes == 0) return;
            lock (owner._gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                Pending pending = owner._queues[function];
                if (length > _bytes) owner.Check(function, pending, length - _bytes, false);
                pending.Bytes += length - _bytes;
                _bytes = length;
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_disposed) return;
                _disposed = true;
                ReleaseFile();
                if (owner._queues.TryGetValue(function, out var pending))
                {
                    pending.Count--;
                    pending.Bytes -= _bytes;
                }
            }
        }
    }

    private AsyncAdmissionOptions Options => options;
}
