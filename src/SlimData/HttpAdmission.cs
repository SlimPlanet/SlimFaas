using System.Collections.Immutable;
using System.Text;
using MemoryPack;
using Table = System.Collections.Immutable.ImmutableDictionary<string, System.ReadOnlyMemory<byte>>;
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
    // Keep the original eight MemoryPack positions. Old snapshots stored
    // async transports and callback proofs here too. Split them on first write.
    public List<HttpSlot> Grants { get; set; } = [];
    public Dictionary<string, string> LegacyContracts { get; set; } = new(StringComparer.Ordinal);

    [MemoryPackIgnore] internal Table Contracts { get; private set; } = Table.Empty;
    [MemoryPackIgnore] internal Table Transports { get; private set; } = Table.Empty;
    [MemoryPackIgnore] internal int ExpiryVisits { get; set; }
    [MemoryPackIgnore] internal int Decoded { get; set; } = -1;
    [MemoryPackIgnore] internal int Written { get; private set; }

    internal static string ContractKey(string function) => HttpAdmissionStore.Prefix + "proof:" + function;
    internal static string TransportKey(string function) => HttpAdmissionStore.Prefix + "send:" + function;

    internal void Attach(SlimDataPayload payload, string function)
    {
        Contracts = payload.Hashsets?.GetValueOrDefault(ContractKey(function)) ?? Table.Empty;
        Transports = payload.Hashsets?.GetValueOrDefault(TransportKey(function)) ?? Table.Empty;
        foreach (var (id, value) in LegacyContracts) SetContract(id, value);
        LegacyContracts.Clear();
        if (Grants.Exists(s => s.Owner.Length == 0))
        {
            foreach (var slot in Grants)
                if (slot.Owner.Length == 0) SetTransport(slot);
            Grants.RemoveAll(s => s.Owner.Length == 0);
        }
    }

    // Only capacity and inventory reads need the complete set of charges.
    // Settlements touch the original attempt and its exact transport by proof.
    private HttpSlot[]? _charges;
    [MemoryPackIgnore] internal IEnumerable<HttpSlot> Slots => Transports.IsEmpty ? Grants :
        Grants.Concat(LazyInitializer.EnsureInitialized(ref _charges, () => Transports.Values.Select(
            static bytes => MemoryPackPayload.Deserialize<HttpSlot>(bytes.Span)!).ToArray()));

    internal void SetTransport(HttpSlot slot)
    {
        var encoded = MemoryPackPayload.Serialize(slot);
        Written += encoded.Length;
        Transports = Transports.SetItem(slot.Id, encoded);
        _charges = null;
    }

    internal void RemoveTransport(string proof)
    {
        Transports = Transports.Remove(proof);
        _charges = null;
    }

    internal HttpSlot? Transport(string? proof)
    {
        if (proof is null || !Transports.TryGetValue(proof, out var value)) return null;
        if (Decoded >= 0) Decoded++;
        return MemoryPackPayload.Deserialize<HttpSlot>(value.Span);
    }

    internal string? Contract(string id)
    {
        if (!Contracts.TryGetValue(id, out var value)) return null;
        if (Decoded >= 0) Decoded++;
        return Encoding.UTF8.GetString(value.Span);
    }

    internal void SetContract(string id, string? value)
    {
        if (value is null) Contracts = Contracts.Remove(id);
        else
        {
            var encoded = Encoding.UTF8.GetBytes(value);
            Contracts = Contracts.SetItem(id, encoded);
            Written += encoded.Length;
        }
    }

    private const string ReplayKey = "\0replayed:";
    internal void RequireProof(string id) => SetContract(ReplayKey + id, "");
    internal bool RequiresProof(string id) => Contracts.ContainsKey(ReplayKey + id);
    internal bool ForgetReplay(string id)
    {
        if (!RequiresProof(id)) return false;
        SetContract(ReplayKey + id, null);
        return true;
    }

    internal bool RetireAttempt(string id, bool retry)
    {
        string? contract = Contract(id);
        if (contract is not null) SetContract(id, null);
        if (!retry) return ForgetReplay(id) || contract is not null;
        if (contract is not null && !HttpAdmissionStore.IsFiltered(contract)) RequireProof(id);
        return contract is not null;
    }
}

// Running attempts count through the queue. An unresolved HTTP exchange takes over
// that count at the attempt deadline, even when the previous gateway disappears.
internal static class HttpAdmissionStore
{
    internal const string Prefix = "\0http-admission:";
    internal static HttpBudget? Read(SlimDataPayload payload, string function)
    {
        if (!payload.KeyValues.TryGetValue(Prefix + function, out var value)) return null;
        var budget = MemoryPackPayload.Deserialize<HttpBudget>(value.Span)!;
        budget.Attach(payload, function);
        return budget;
    }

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
        return ApplyRun(operations, start, results, state, out expiryVisits, out _, out _);
    }

    internal static int ApplyRun(SlimDataBatchOperation[] operations, int start,
        SlimDataBatchOperationResult[] results, SlimDataState state, out int expiryVisits, out int decoded, out int written)
    {
        var staged = state.Fork();
        var first = operations[start];
        var mutation = MemoryPackPayload.Deserialize<HttpAdmissionMutation>(first.Value)!;
        string function = mutation.Function;
        var budget = Read(staged.CapturePayload(), function) ?? new();
        budget.Decoded = 0;
        int family = Family(mutation.Action, budget.Batched);
        int i = start;
        bool changed = false;
        while (true)
        {
            var op = operations[i];
            var result = new SlimDataBatchOperationResult { Kind = op.Kind, RequestId = op.RequestId };
            ApplyCore(mutation, staged, budget, op.NowTicks, result);
            results[i++] = result;
            changed |= result.Applied;
            if (family == 0 || i == operations.Length || operations[i].Kind != first.Kind ||
                operations[i].Key != first.Key) break;
            mutation = MemoryPackPayload.Deserialize<HttpAdmissionMutation>(operations[i].Value)!;
            if (mutation.Function != function || Family(mutation.Action, budget.Batched) != family) break;
        }
        written = 0;
        if (changed)
        {
            written = Save(staged, function, budget);
            state.Replace(staged.Capture());
        }
        decoded = budget.Decoded;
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
        if (budget is not null && budget.Grants.RemoveAll(s => s.Id.Length == 0) > 0)
            Save(state, function, budget);
    }

    internal static int Save(SlimDataState state, string function, HttpBudget budget)
    {
        string key = Prefix + function;
        var tables = state.Hashsets;
        tables = Update(tables, HttpBudget.ContractKey(function), budget.Contracts);
        tables = Update(tables, HttpBudget.TransportKey(function), budget.Transports);
        if (tables != state.Hashsets) state.Hashsets = tables;
        if (budget.Maximum == 0 && budget.Grants.Count == 0 && budget.Contracts.IsEmpty && budget.Transports.IsEmpty)
        {
            state.KeyValues = state.KeyValues.Remove(key);
            return budget.Written;
        }
        var encoded = MemoryPackPayload.Serialize(budget);
        state.KeyValues = state.KeyValues.SetItem(key, encoded);
        return budget.Written + encoded.Length;

        static ImmutableDictionary<string, Table> Update(ImmutableDictionary<string, Table> map, string name, Table rows) =>
            rows.IsEmpty ? map.Remove(name) : map.SetItem(name, rows);
    }

    private static void ApplyCore(HttpAdmissionMutation m, SlimDataState state, HttpBudget budget,
        long now, SlimDataBatchOperationResult result)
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
                bool Retired(HttpSlot s) => m.Retired.Contains(s.Incarnation) &&
                    s.Predates(m.ValidUntilTicks, budget.LastGrantTicks);
                if (m.Retired.Length > 0)
                    foreach (var charge in budget.Slots)
                        if (charge.Owner.Length == 0 && Retired(charge)) budget.RemoveTransport(charge.Id);
                budget.Grants.RemoveAll(s => s.Id.Length == 0 || Retired(s));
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
                    budget.Grants.RemoveAll(s => s.Id.Length == 0);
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
                int index = budget.Grants.FindIndex(s => s.Owner == m.Owner && s.Id == m.Id);
                if (index < 0) return;
                var slot = budget.Grants[index];
                if (m.Action == HttpAdmissionAction.Uncertain)
                    budget.Grants[index] = slot with { Uncertain = true };
                else if (budget.Batched && m.Revision == budget.Revision && m.Term == budget.Term)
                {
                    budget.Grants[index] = slot with { Id = "", Uncertain = false };
                    budget.LastGrantTicks = now;
                }
                else
                    budget.Grants.RemoveAt(index);
                break;
            case HttpAdmissionAction.WorkerResponse:
                if (!Complete(m, budget, state, now, result)) return;
                break;
            case HttpAdmissionAction.ExpireCallback:
                string key = "Queue:" + m.Function;
                var expired = state.Queue(key);
                if (DeadLetterStateMachine.IsManaged(state, key) ||
                    expired.Find(m.Id) is not { } terminal || !terminal.IsTimeout(now) || !terminal.IsFinished(now) ||
                    m.ProofHash is null || m.ProofHash != ExpiryProof(m.Function, terminal, budget)) return;
                state.SetQueue(key, expired.Remove(m.Id));
                budget.SetContract(m.Id, null);
                budget.ForgetReplay(m.Id);
                result.ElementId = m.Id;
                break;
            case HttpAdmissionAction.ReturnUnsent:
            case HttpAdmissionAction.Callback:
            case HttpAdmissionAction.Response:
                var attempt = m.Action == HttpAdmissionAction.Callback ? null : budget.Transport(m.ProofHash);
                if (m.Action == HttpAdmissionAction.ReturnUnsent && attempt is { Uncertain: true }) return;
                bool completed = Complete(m, budget, state, now, result);
                if (m.Action != HttpAdmissionAction.Callback && m.ProofHash is not null)
                {
                    // A late response settles the transport, but an open strict attempt
                    // must never become eligible for an ID-only legacy callback.
                    bool late = !completed && m.Action == HttpAdmissionAction.Response &&
                        budget.Contract(m.Id) == Pending + m.ProofHash;
                    if (late)
                    {
                        var open = state.Queue("Queue:" + m.Function).Find(m.Id);
                        if (IsOpen(open, m.Function, m.ProofHash))
                        {
                            budget.SetContract(m.Id, Settled + m.ProofHash);
                            string queueKey = "Queue:" + m.Function;
                            state.SetQueue(queueKey, state.Queue(queueKey).Release(open!));
                        }
                        else budget.SetContract(m.Id, null);
                    }
                    if (attempt is not null)
                    {
                        if (m.Source is "Transport" or "DeliveryTimeout")
                            budget.SetTransport(attempt with { Uncertain = true, CountFromTicks = now });
                        else budget.RemoveTransport(attempt.Id);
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
            budget.SetContract(item.Id, (strict ? Pending : Filtered) + proof);
            if (strict)
                budget.SetTransport(new("", pod.Incarnation, pod.Target, proof,
                    CountFromTicks: item.LastRetryTimeTicks + item.HttpTimeoutTicks));
        }
        state.SetQueue(key, queue);
    }

    private static void Acquire(HttpBudget budget, PodBudget pod, HttpAdmissionMutation m, int available, long now)
    {
        var slot = new HttpSlot(m.Owner, pod.Incarnation, pod.Target, m.Id, CountFromTicks: now);
        int index = budget.Grants.FindIndex(s => s.Id.Length == 0 && s.Owner == m.Owner && s.Incarnation == pod.Incarnation);
        if (index >= 0)
        {
            budget.Grants[index] = slot;
            return;
        }
        // Revoke unused grants before redistributing them. Each use must pass a
        // new committed validation, so an old owner cannot spend a revoked grant.
        int idle = budget.Grants.Count(s => s.Id.Length == 0);
        if (idle >= available)
        {
            budget.Grants.RemoveAll(s => s.Id.Length == 0);
            idle = 0;
        }
        budget.Grants.Add(slot);
        if (budget.Batched)
            for (int i = 1; i < Math.Min(4, available - idle); i++)
                budget.Grants.Add(slot with { Id = "" });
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
        budget?.Contract(id) is { } contract &&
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
        string contract = budget!.Contract(id)!;
        string proof = Proof(function, item);
        return version == ReplayVersion(contract) && (contract == Pending + proof || contract == Filtered + proof) &&
            !budget.Transports.ContainsKey(proof) ? item : null;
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
        budget.SetContract(item.Id, null);
        state.SetQueue(key, queue.Set(item.WithAttempts(item.RetryQueueElements.RemoveAt(item.NumberOfTries() - 1))));
    }

    // A replacement may have only the durable marker if its worker vanished
    // before recording the 202. Bind cleanup to that exact queue transaction.
    internal static string? ExpiryProof(string function, QueueElement item, HttpBudget budget)
    {
        var contract = budget.Contract(item.Id);
        if (contract is null) return budget.RequiresProof(item.Id) ? Proof(function, item) : null;
        if (contract.StartsWith(Pending, StringComparison.Ordinal) || IsFiltered(contract)) return null;
        string proof = Proof(function, item);
        return contract == proof || contract == Settled + proof ? contract : null;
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
        SlimDataBatchOperationResult result)
    {
        string key = "Queue:" + m.Function;
        var queue = state.Queue(key);
        var item = queue.Find(m.Id);
        if (item is null)
            return m.Action == HttpAdmissionAction.Callback && m.Source == "LegacyCallback";
        if (item.NumberOfTries() == 0 || item.RetryQueueElements[^1].EndTimeStamp != 0) return false;

        string expected = Proof(m.Function, item);
        var phase = Phase(budget, item.Id, expected);
        if (!Accepts(m, item, phase, expected, budget.RequiresProof(item.Id), now)) return false;
        if (m.Action == HttpAdmissionAction.ReturnUnsent)
        {
            if (phase != AttemptPhase.Strict && DeadLetterStateMachine.IsAwaitingCallback(state, m.Function, m.Id))
                return false;
            if (phase == AttemptPhase.Superseded) budget.RequireProof(item.Id);
            RestoreAttempt(state, key, queue, item, budget);
            return true;
        }

        bool awaiting = m.Status == 202;
        bool callback = m.Action == HttpAdmissionAction.Callback;
        if (callback && phase == AttemptPhase.Deferred) result.ElementId = item.Id;
        if (phase == AttemptPhase.Superseded) budget.RequireProof(item.Id);
        if (awaiting) state.SetQueue(key, queue.Release(item));
        budget.SetContract(m.Id, awaiting && (m.Action != HttpAdmissionAction.WorkerResponse || budget.RequiresProof(item.Id))
            ? expected : null);
        if (DeadLetterStateMachine.IsManaged(state, key))
            DeadLetterStateMachine.Apply(new DeadLetterMutation
            {
                Action = awaiting ? DeadLetterAction.AwaitingCallback : DeadLetterAction.Complete,
                Function = m.Function, ElementId = m.Id, HttpStatus = m.Status,
                Source = callback ? "Callback" : m.Source, NowTicks = now
            }, state, budget);
        else if (!awaiting)
            SlimDataInterpreter.DoListCallbackAsync(new ListCallbackCommand
            {
                Key = key, NowTicks = now, CallbackElements = [new(m.Id, m.Status)]
            }, state).AsTask().GetAwaiter().GetResult();

        if (state.Queue(key).Find(m.Id) is null)
        {
            budget.ForgetReplay(item.Id);
            // Only the commit can grant permission to delete the offloaded body.
            if (!callback && !DeadLetterStateMachine.RetainsPayload(state, m.Function, m.Id))
                result.ElementId = item.Id;
        }
        else if (!awaiting && (phase == AttemptPhase.Deferred ||
            m.Source is "Transport" or "DeliveryTimeout" && phase == AttemptPhase.Strict))
            budget.RequireProof(item.Id);
        return true;
    }

    private enum AttemptPhase { Ordinary, Filtered, Strict, Deferred, Settled, Superseded }

    private static AttemptPhase Phase(HttpBudget budget, string id, string proof)
    {
        string? value = budget.Contract(id);
        if (value == proof) return AttemptPhase.Deferred;
        if (value == Settled + proof) return AttemptPhase.Settled;
        if (value == Pending + proof || budget.Transports.ContainsKey(proof)) return AttemptPhase.Strict;
        if (value == Filtered + proof) return AttemptPhase.Filtered;
        // A pre-upgrade snapshot can still hold an older 202 on an ordinary retry.
        return value is null || IsFiltered(value) ? AttemptPhase.Ordinary : AttemptPhase.Superseded;
    }

    private static bool Accepts(HttpAdmissionMutation m, QueueElement item, AttemptPhase phase,
        string expected, bool requiresProof, long now)
    {
        if (phase == AttemptPhase.Settled) return false;
        if (m.Action == HttpAdmissionAction.Callback)
        {
            if (phase is AttemptPhase.Strict or AttemptPhase.Filtered ||
                phase == AttemptPhase.Deferred && !item.IsRunning(now)) return false;
            return m.ProofHash is { } proof ? proof == expected :
                !requiresProof && phase != AttemptPhase.Superseded &&
                (phase != AttemptPhase.Deferred || item.NumberOfTries() == 1);
        }
        if (m.ProofHash != expected || phase == AttemptPhase.Deferred) return false;
        return m.Action switch
        {
            HttpAdmissionAction.WorkerResponse => phase != AttemptPhase.Strict,
            HttpAdmissionAction.Response => phase == AttemptPhase.Strict && item.IsRunning(now),
            HttpAdmissionAction.ReturnUnsent => true,
            _ => false
        };
    }
}
