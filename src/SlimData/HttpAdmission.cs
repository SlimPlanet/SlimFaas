using MemoryPack;
using SlimData.Commands;

namespace SlimData;

public enum HttpAdmissionAction : byte { Configure, Acquire, Release, Dequeue, Response, Callback, Uncertain, ReturnUnsent, ExpireCallback, WorkerResponse, DequeueFiltered, ReplayQuarantined }

[MemoryPackable]
public sealed partial record PodBudget(string Target, string Incarnation, int Capacity, bool Sync, bool Async);

[MemoryPackable]
public sealed partial record HttpAdmissionMutation
{
    public HttpAdmissionAction Action { get; init; }
    public string Function { get; init; } = "";
    public string Owner { get; init; } = "";
    public string Id { get; init; } = "";
    public long Term { get; init; }
    public long Revision { get; init; }
    public int Maximum { get; init; }
    public bool Batched { get; init; }
    public PodBudget[] Pods { get; init; } = [];
    public string[] Retired { get; init; } = [];
    public string Incarnation { get; init; } = "";
    public long ValidUntilTicks { get; init; } = long.MaxValue;
    public int Count { get; init; } = 1;
    public int Status { get; init; }
    public string? ProofHash { get; init; }
    public string Source { get; init; } = "Http";
}

[MemoryPackable]
internal sealed partial record HttpSlot(string Owner, string Incarnation, string Target, string Id, bool Uncertain = false,
    long CountFromTicks = 0)
{
    // Sync slots are charged immediately. Reuse the existing timestamp field for
    // their grant time without changing the persisted MemoryPack layout.
    internal bool CountsAt(long now) => Id.Length != 0 && (Owner.Length != 0 || Uncertain || CountFromTicks <= now);
    internal bool Predates(long observedAt, long lastGrant) =>
        observedAt > 0 && observedAt > (CountFromTicks == 0 ? lastGrant : CountFromTicks);
}

[MemoryPackable]
internal sealed partial class HttpBudget
{
    public long Term { get; set; }
    public long Revision { get; set; }
    public int Maximum { get; set; }
    public bool Batched { get; set; }
    public long LastGrantTicks { get; set; }
    public PodBudget[] Pods { get; set; } = [];
    public List<HttpSlot> Slots { get; set; } = [];
    [MemoryPackIgnore]
    internal int ExpiryVisits { get; set; }

    // Keep proof requirements separate from the current attempt contract.
    // Reuse the persisted replay marker after ambiguous callback timeouts.
    private const string ReplayKey = "\0replayed:";
    internal void RequireProof(string id) => Awaiting[ReplayKey + id] = "";
    internal bool RequiresProof(string id) => Awaiting.ContainsKey(ReplayKey + id);
    internal bool ForgetReplay(string id) => Awaiting.Remove(ReplayKey + id);

    internal bool RetireAttempt(string id, bool retry)
    {
        bool changed = Awaiting.Remove(id, out var contract);
        if (!retry) return ForgetReplay(id) || changed;
        // A timed-out strict callback can still arrive after an ordinary pop.
        if (changed && !HttpAdmissionStore.IsFiltered(contract!)) RequireProof(id);
        return changed;
    }
    public Dictionary<string, string> Awaiting { get; set; } = new(StringComparer.Ordinal);
}

// Running attempts count through the queue. An unresolved HTTP exchange takes over
// that count at the attempt deadline, even when the previous gateway disappears.
internal static class HttpAdmissionStore
{
    internal const string Prefix = "\0http-admission:";
    internal static HttpBudget? Read(SlimDataPayload payload, string function) =>
        payload.KeyValues.TryGetValue(Prefix + function, out var value)
            ? MemoryPackPayload.Deserialize<HttpBudget>(value.Span) : null;

    internal static void Validate(HttpAdmissionMutation m)
    {
        if (!Enum.IsDefined(m.Action) || string.IsNullOrWhiteSpace(m.Function) || m.Maximum < 0 ||
            m.Pods is null || m.Retired is null || m.Count is < 1 or > 1024 ||
            m.Pods.Any(p => p is null || p.Capacity < 0 || string.IsNullOrEmpty(p.Incarnation) ||
                string.IsNullOrEmpty(p.Target)) || m.Pods.Select(p => p.Incarnation).Distinct().Count() != m.Pods.Length ||
            (m.Action != HttpAdmissionAction.Configure && string.IsNullOrEmpty(m.Id)) ||
            (m.Action is HttpAdmissionAction.Acquire or HttpAdmissionAction.Release or HttpAdmissionAction.Uncertain &&
                string.IsNullOrEmpty(m.Owner)))
            throw new InvalidDataException("Invalid HTTP admission command.");
    }

    internal static int Available(SlimDataPayload payload, string function, HttpBudget budget, PodBudget pod, long now,
        int? maximum = null)
    {
        var running = DurableStreamStore.ReservationRunning(payload, function, pod.Target, now);
        int total = running.Total, local = running.Replica;
        foreach (var slot in budget.Slots)
        {
            if (!slot.CountsAt(now)) continue;
            total++;
            if (slot.Incarnation == pod.Incarnation) local++;
        }
        return Math.Max(0, Math.Min((maximum ?? budget.Maximum) - total, pod.Capacity - local));
    }

    internal static void Apply(HttpAdmissionMutation m, SlimDataState state, long now, SlimDataBatchOperationResult result)
    {
        var staged = state.Fork();
        var budget = Read(staged.CapturePayload(), m.Function) ?? new();
        ApplyCore(m, staged, budget, now, result);
        if (!result.Applied) return;
        Save(staged, m.Function, budget);
        state.Replace(staged.Capture());
    }

    // One producer request, one queue, one kind of transition. Keep each
    // operation's original time, reply and position, including rejected proofs.
    internal static int ApplyRun(SlimDataBatchOperation[] operations, int start,
        SlimDataBatchOperationResult[] results, SlimDataState state) =>
        ApplyRun(operations, start, results, state, out _);

    internal static int ApplyRun(SlimDataBatchOperation[] operations, int start,
        SlimDataBatchOperationResult[] results, SlimDataState state, out int expiryVisits)
    {
        var staged = state.Fork();
        var first = operations[start];
        var mutation = MemoryPackPayload.Deserialize<HttpAdmissionMutation>(first.Value)!;
        string function = mutation.Function;
        var budget = Read(staged.CapturePayload(), function) ?? new();
        int family = Family(mutation.Action, budget.Batched);
        // Completion runs only settle existing transports. Keep their indexes
        // stable and compact released slots once, preserving the original order.
        Dictionary<string, int>? transports = null;
        if (family == 1 && start + 1 < operations.Length && budget.Slots.Count > 0)
        {
            transports = new(StringComparer.Ordinal);
            for (int j = 0; j < budget.Slots.Count; j++)
                if (budget.Slots[j] is { Owner.Length: 0, Id.Length: > 0 } slot) transports.Add(slot.Id, j);
        }
        int i = start;
        bool changed = false;
        while (true)
        {
            var op = operations[i];
            var result = new SlimDataBatchOperationResult { Kind = op.Kind, RequestId = op.RequestId };
            ApplyCore(mutation, staged, budget, op.NowTicks, result, transports);
            results[i++] = result;
            changed |= result.Applied;
            if (family == 0 || i == operations.Length || operations[i].Kind != first.Kind ||
                operations[i].Key != first.Key) break;
            mutation = MemoryPackPayload.Deserialize<HttpAdmissionMutation>(operations[i].Value)!;
            if (mutation.Function != function || Family(mutation.Action, budget.Batched) != family) break;
        }
        if (changed)
        {
            if (transports is not null) budget.Slots.RemoveAll(s => s.Owner.Length == 0 && s.Id.Length == 0);
            Save(staged, function, budget);
            state.Replace(staged.Capture());
        }
        expiryVisits = budget.ExpiryVisits;
        return i;
    }

    private static int Family(HttpAdmissionAction action, bool batched) => action switch
    {
        HttpAdmissionAction.Callback or HttpAdmissionAction.Response or HttpAdmissionAction.WorkerResponse or HttpAdmissionAction.ReturnUnsent => 1,
        HttpAdmissionAction.Acquire or HttpAdmissionAction.Release or HttpAdmissionAction.Uncertain when batched => 2,
        _ => 0
    };

    internal static void ReclaimIdle(SlimDataState state, string function)
    {
        var budget = Read(state.CapturePayload(), function);
        if (budget is not null && budget.Slots.RemoveAll(s => s.Id.Length == 0) > 0)
            Save(state, function, budget);
    }

    internal static void Save(SlimDataState state, string function, HttpBudget budget)
    {
        string key = Prefix + function;
        state.KeyValues = budget.Maximum == 0 && budget.Slots.Count == 0 && budget.Awaiting.Count == 0
            ? state.KeyValues.Remove(key)
            : state.KeyValues.SetItem(key, MemoryPackPayload.Serialize(budget));
    }

    private static void ApplyCore(HttpAdmissionMutation m, SlimDataState state, HttpBudget budget,
        long now, SlimDataBatchOperationResult result, Dictionary<string, int>? transports = null)
    {
        result.Applied = false;
        if (state.ApplyingTerm != 0 && m.Term != state.ApplyingTerm &&
            m.Action is HttpAdmissionAction.Configure or HttpAdmissionAction.Acquire or HttpAdmissionAction.Dequeue or HttpAdmissionAction.DequeueFiltered)
            return;
        var payload = state.CapturePayload();
        switch (m.Action)
        {
            case HttpAdmissionAction.Configure:
                if (m.Term < budget.Term || m.Term == budget.Term && m.Revision <= budget.Revision) return;
                budget.Term = m.Term;
                budget.Revision = m.Revision;
                budget.Batched = m.Batched;
                budget.Maximum = m.Maximum;
                budget.Pods = m.Pods;
                // Outstanding dispatches survive policy changes. Only confirmed retirement
                // of their actual incarnation permits reclamation without a completion.
                budget.Slots.RemoveAll(s => s.Id.Length == 0 ||
                    m.Retired.Contains(s.Incarnation) && s.Predates(m.ValidUntilTicks, budget.LastGrantTicks));
                break;
            case HttpAdmissionAction.DequeueFiltered:
                if (budget.Maximum > 0 || now >= m.ValidUntilTicks || m.Pods is not [var selected] ||
                    !selected.Async || m.Count > selected.Capacity) return;
                // Older filtered commands did not carry a function maximum.
                int remaining = Available(payload, m.Function, budget, selected, now,
                    m.Maximum == 0 ? int.MaxValue : m.Maximum);
                if (remaining == 0) return;
                Dequeue(m, state, budget, now, result, selected, Math.Min(m.Count, remaining), strict: false);
                break;
            case HttpAdmissionAction.ReplayQuarantined:
                if (!Replay(m, state, budget, now)) return;
                break;
            case HttpAdmissionAction.Acquire:
            case HttpAdmissionAction.Dequeue:
                if (m.Term != budget.Term || m.Revision != budget.Revision || now >= m.ValidUntilTicks) return;
                var pod = budget.Pods.FirstOrDefault(p => p.Incarnation == m.Incarnation);
                bool asyncPath = m.Action == HttpAdmissionAction.Dequeue;
                if (pod is null || !(asyncPath ? pod.Async : pod.Sync)) return;
                int available = Available(payload, m.Function, budget, pod, now);
                if (available == 0) return;
                if (asyncPath)
                {
                    budget.Slots.RemoveAll(s => s.Id.Length == 0);
                    Dequeue(m, state, budget, now, result, pod, Math.Min(available, m.Count), strict: true);
                }
                else
                {
                    if (budget.Slots.Any(s => s.Id == m.Id)) return;
                    Acquire(budget, pod, m, available, now);
                    budget.LastGrantTicks = now;
                }
                break;
            case HttpAdmissionAction.Release:
            case HttpAdmissionAction.Uncertain:
                int index = budget.Slots.FindIndex(s => s.Owner == m.Owner && s.Id == m.Id);
                if (index < 0) return;
                var slot = budget.Slots[index];
                if (m.Action == HttpAdmissionAction.Uncertain)
                    budget.Slots[index] = slot with { Uncertain = true };
                else if (budget.Batched && m.Revision == budget.Revision && m.Term == budget.Term)
                {
                    budget.Slots[index] = slot with { Id = "", Uncertain = false };
                    budget.LastGrantTicks = now;
                }
                else
                    budget.Slots.RemoveAt(index);
                break;
            case HttpAdmissionAction.WorkerResponse:
                if (!Complete(m, budget, state, now, result, transports)) return;
                break;
            case HttpAdmissionAction.ExpireCallback:
                string key = "Queue:" + m.Function;
                var expired = state.Queue(key);
                if (DeadLetterStateMachine.IsManaged(state, key) ||
                    expired.Find(m.Id) is not { } terminal || !terminal.IsTimeout(now) || !terminal.IsFinished(now) ||
                    m.ProofHash is null || budget.Awaiting.GetValueOrDefault(m.Id) != m.ProofHash ||
                    PendingReturn(budget, m.Id) || !MatchesProof(m.Function, terminal, m.ProofHash)) return;
                state.SetQueue(key, expired.Remove(m.Id));
                budget.Awaiting.Remove(m.Id);
                budget.ForgetReplay(m.Id);
                result.ElementId = m.Id;
                break;
            case HttpAdmissionAction.ReturnUnsent:
            case HttpAdmissionAction.Callback:
            case HttpAdmissionAction.Response:
                int attempt = m.ProofHash is null ? -1 : TransportIndex(budget, transports, m.ProofHash);
                if (m.Action == HttpAdmissionAction.ReturnUnsent && attempt >= 0 && budget.Slots[attempt].Uncertain) return;
                bool completed = Complete(m, budget, state, now, result, transports);
                if (m.Action != HttpAdmissionAction.Callback && m.ProofHash is not null)
                {
                    // A late response settles the transport, but an open strict attempt
                    // must never become eligible for an ID-only legacy callback.
                    bool late = !completed && m.Action == HttpAdmissionAction.Response &&
                        budget.Awaiting.GetValueOrDefault(m.Id) == Pending + m.ProofHash;
                    if (late)
                    {
                        var open = state.Queue("Queue:" + m.Function).Find(m.Id);
                        if (IsOpen(open, m.Function, m.ProofHash))
                        {
                            budget.Awaiting[m.Id] = Settled + m.ProofHash;
                            string queueKey = "Queue:" + m.Function;
                            state.SetQueue(queueKey, state.Queue(queueKey).Release(open!));
                        }
                        else budget.Awaiting.Remove(m.Id);
                    }
                    if (attempt >= 0)
                    {
                        // An old owner's late response may settle its own slot,
                        // but cannot complete a later attempt of the same job.
                        if (m.Source is "Transport" or "DeliveryTimeout")
                            budget.Slots[attempt] = budget.Slots[attempt] with { Uncertain = true, CountFromTicks = now };
                        else if (transports is null)
                            budget.Slots.RemoveAt(attempt);
                        else
                        {
                            transports.Remove(m.ProofHash);
                            budget.Slots[attempt] = budget.Slots[attempt] with { Id = "" };
                        }
                    }
                    else if (!completed && !late) return;
                }
                else if (!completed) return;
                break;
            default:
                return;
        }

        result.Applied = true;
    }

    private static void Dequeue(HttpAdmissionMutation m, SlimDataState state, HttpBudget budget, long now,
        SlimDataBatchOperationResult result, PodBudget pod, int count, bool strict)
    {
        SlimDataInterpreter.Pop(new()
        {
            Key = "Queue:" + m.Function, NowTicks = now, TransactionId = m.Id,
            Count = count, ReservedIps = Enumerable.Repeat(pod.Target, count).ToArray()
        }, state, result, budget);
        if (result.QueueItems is not { Length: > 0 }) return;
        string key = "Queue:" + m.Function;
        var queue = state.Queue(key);
        foreach (var item in result.QueueItems)
        {
            queue = queue.Protect(item.Id);
            string proof = StreamPublication.HashText(StreamPublication.Token(m.Function, item.Id, item.TryNumber, m.Id));
            // The pop and its return protection must commit together, even
            // when the policy doesn't charge a strict transport slot.
            budget.Awaiting[item.Id] = (strict ? Pending : Filtered) + proof;
            if (strict)
                budget.Slots.Add(new("", pod.Incarnation, pod.Target, proof,
                    CountFromTicks: item.LastRetryTimeTicks + item.HttpTimeoutTicks));
        }
        state.SetQueue(key, queue);
    }

    private static void Acquire(HttpBudget budget, PodBudget pod, HttpAdmissionMutation m, int available, long now)
    {
        var slot = new HttpSlot(m.Owner, pod.Incarnation, pod.Target, m.Id, CountFromTicks: now);
        int index = budget.Slots.FindIndex(s => s.Id.Length == 0 && s.Owner == m.Owner && s.Incarnation == pod.Incarnation);
        if (index >= 0)
        {
            budget.Slots[index] = slot;
            return;
        }
        // Revoke unused grants before redistributing them. Each use must pass a
        // new committed validation, so an old owner cannot spend a revoked grant.
        int idle = budget.Slots.Count(s => s.Id.Length == 0);
        if (idle >= available)
        {
            budget.Slots.RemoveAll(s => s.Id.Length == 0);
            idle = 0;
        }
        budget.Slots.Add(slot);
        if (budget.Batched)
            for (int i = 1; i < Math.Min(4, available - idle); i++)
                budget.Slots.Add(slot with { Id = "" });
    }

    private static bool IsOpen(QueueElement? item, string function, string proof) =>
        item is not null && item.NumberOfTries() > 0 && item.RetryQueueElements[^1].EndTimeStamp == 0 &&
        Proof(function, item) == proof;

    private const string Pending = "pending:";
    private const string Filtered = "filtered:";
    private const string Settled = "settled:";
    internal static bool IsFiltered(string contract) => contract.StartsWith(Filtered, StringComparison.Ordinal);

    // The transaction contract is the return index. Retiring a backend releases
    // capacity but cannot prove a POST was sent. A late outcome closes the return
    // window without making an expired attempt eligible for a legacy callback.
    internal static bool PendingReturn(HttpBudget? budget, string id) =>
        budget?.Awaiting.TryGetValue(id, out var contract) == true &&
        (contract.StartsWith(Pending, StringComparison.Ordinal) || contract.StartsWith(Filtered, StringComparison.Ordinal));

    // The operator sees an opaque version, never a producer token. This view
    // also covers pending contracts restored from pre-quarantine snapshots.
    internal static string ReplayVersion(string contract) => StreamPublication.HashText("replay:" + contract);

    internal static bool CaptureEnabled(SlimDataPayload payload, string function) =>
        payload.KeyValues.TryGetValue(DeadLetterKeys.Policy(function), out var bytes) &&
        MemoryPackPayload.Deserialize<DeadLetterPolicy>(bytes.Span)?.Enabled == true;

    internal static QueueElement? ReplayCandidate(SlimDataPayload payload, HttpBudget? budget, string function,
        string id, string? version, long now)
    {
        if (!PendingReturn(budget, id) || CaptureEnabled(payload, function) ||
            payload.Queue("Queue:" + function).Find(id) is not { } item || !item.IsTimeout(now)) return null;
        string contract = budget!.Awaiting[id];
        string proof = Proof(function, item);
        return version == ReplayVersion(contract) && (contract == Pending + proof || contract == Filtered + proof) &&
            TransportIndex(budget, null, proof) < 0 ? item : null;
    }

    private static bool Replay(HttpAdmissionMutation m, SlimDataState state, HttpBudget budget, long now)
    {
        string key = "Queue:" + m.Function;
        var queue = state.Queue(key);
        if (ReplayCandidate(state.CapturePayload(), budget, m.Function, m.Id, m.ProofHash, now) is not { } item)
            return false;
        // A late owner and explicit replay race on the same contract. Only the
        // first commit restores the original position, body and retry number.
        RestoreAttempt(state, key, queue, item, budget);
        budget.RequireProof(item.Id);
        return true;
    }

    private static void RestoreAttempt(SlimDataState state, string key, IndexedQueue queue, QueueElement item, HttpBudget budget)
    {
        budget.Awaiting.Remove(item.Id);
        state.SetQueue(key, queue.Set(item.WithAttempts(item.RetryQueueElements.RemoveAt(item.NumberOfTries() - 1))));
    }

    private static int TransportIndex(HttpBudget budget, Dictionary<string, int>? transports, string proof) =>
        transports?.GetValueOrDefault(proof, -1) ??
        budget.Slots.FindIndex(s => s.Owner.Length == 0 && s.Id == proof);

    internal static bool MatchesProof(string function, QueueElement item, string contract)
    {
        string proof = Proof(function, item);
        return contract == proof || contract == Settled + proof;
    }

    internal static string Proof(string function, QueueElement item) =>
        StreamPublication.HashText(StreamPublication.Token(function, item.Id, item.GetTryNumber(),
            item.RetryQueueElements[^1].IdTransaction));

    internal static bool OwnsAttempt(SlimDataPayload payload, string function, QueueData message, long now)
    {
        if (message.ProducerToken is null || message.LastRetryTimeTicks + message.HttpTimeoutTicks <= now)
            return false;
        var item = payload.Queue("Queue:" + function).Find(message.Id);
        return item is not null && item.IsRunning(now) && item.GetTryNumber() == message.TryNumber &&
            item.GetLastRetryTimeTicks() == message.LastRetryTimeTicks &&
            message.ProducerToken == StreamPublication.Token(function, item.Id, item.GetTryNumber(),
                item.RetryQueueElements[^1].IdTransaction);
    }

    private static bool Complete(HttpAdmissionMutation m, HttpBudget budget, SlimDataState state, long now,
        SlimDataBatchOperationResult result, Dictionary<string, int>? transports)
    {
        string key = "Queue:" + m.Function;
        var queue = state.Queue(key);
        var item = queue.Find(m.Id);
        if (item is null)
            return m.Action == HttpAdmissionAction.Callback && m.Source == "LegacyCallback";
        if (item.NumberOfTries() > 0 && item.RetryQueueElements[^1].EndTimeStamp == 0)
        {
            string expected = Proof(m.Function, item);
            string? contract = budget.Awaiting.GetValueOrDefault(m.Id);
            bool awaitingCallback = contract == expected;
            if (contract == Settled + expected) return false;
            bool pending = contract == Pending + expected || TransportIndex(budget, transports, expected) >= 0;
            bool running = item.IsRunning(now);
            // Older snapshots can contain the previous strict 202 proof on a
            // running legacy retry. Preserve its protection on the next write.
            bool superseded = contract is not null && !awaitingCallback && !pending && !IsFiltered(contract);
            if (m.Action == HttpAdmissionAction.Callback)
            {
                // A late legacy success may still settle the original attempt until it is replaced.
                // Strict proofs remain binding even after the annotation is removed.
                if (pending || contract == Filtered + expected || (awaitingCallback && !running) ||
                    m.ProofHash is null && (superseded || budget.RequiresProof(item.Id) || awaitingCallback && item.NumberOfTries() != 1) ||
                    m.ProofHash is not null && m.ProofHash != expected) return false;
                // Legacy attempts have neither a pending proof nor a strict 202.
                if (awaitingCallback) result.ElementId = item.Id;
            }
            else if (m.Action == HttpAdmissionAction.WorkerResponse)
            {
                // Internal Local and Default acknowledgements must name the exact pop.
                if (pending || awaitingCallback || m.ProofHash != expected) return false;
            }
            else if (awaitingCallback || m.ProofHash != expected ||
                (!running && m.Action != HttpAdmissionAction.ReturnUnsent)) return false;

            if (m.Action == HttpAdmissionAction.ReturnUnsent)
            {
                // Metric-filtered Local and Default pops carry a transaction proof but no strict slot.
                if (!pending && DeadLetterStateMachine.IsAwaitingCallback(state, m.Function, m.Id)) return false;
                if (superseded) budget.RequireProof(item.Id);
                RestoreAttempt(state, key, queue, item, budget);
                return true;
            }

            if (m.Action == HttpAdmissionAction.Response && !pending) return false;
            if (superseded) budget.RequireProof(item.Id);
            bool awaiting = m.Status == 202;
            // The validated ordinary pop supersedes any older strict callback proof.
            // Transport slots are settled separately, by their own proof.
            if (awaiting) state.SetQueue(key, queue.Release(item));
            if (awaiting && (m.Action != HttpAdmissionAction.WorkerResponse || budget.RequiresProof(item.Id)))
                budget.Awaiting[m.Id] = expected;
            else budget.Awaiting.Remove(m.Id);
            if (DeadLetterStateMachine.IsManaged(state, key))
            {
                DeadLetterStateMachine.Apply(new DeadLetterMutation
                {
                    Action = awaiting ? DeadLetterAction.AwaitingCallback : DeadLetterAction.Complete,
                    Function = m.Function, ElementId = m.Id, HttpStatus = m.Status, Source = m.Action == HttpAdmissionAction.Callback ? "Callback" : m.Source, NowTicks = now
                }, state, budget);
            }
            else if (!awaiting)
                SlimDataInterpreter.DoListCallbackAsync(new ListCallbackCommand
                {
                    Key = key, NowTicks = now, CallbackElements = [new(m.Id, m.Status)]
                }, state).AsTask().GetAwaiter().GetResult();
            // A late response can settle an old slot without settling the message.
            if (state.Queue(key).Find(m.Id) is null)
            {
                budget.ForgetReplay(item.Id);
                if (m.Action is HttpAdmissionAction.Response or HttpAdmissionAction.WorkerResponse)
                    result.ElementId = item.Id;
            }
            return true;
        }
        return false;
    }
}
