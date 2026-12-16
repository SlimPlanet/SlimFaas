using MemoryPack;
using SlimData.Commands;

namespace SlimData;

public enum HttpAdmissionAction : byte { Configure, Acquire, Release, Dequeue, Response, Callback, Uncertain, ReturnUnsent, ExpireCallback, WorkerResponse }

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

    internal static int Available(SlimDataPayload payload, string function, HttpBudget budget, PodBudget pod, long now)
    {
        var running = DurableStreamStore.ReservationRunning(payload, function, pod.Target, now);
        int total = running.Total, local = running.Replica;
        foreach (var slot in budget.Slots)
        {
            if (!slot.CountsAt(now)) continue;
            total++;
            if (slot.Incarnation == pod.Incarnation) local++;
        }
        return Math.Max(0, Math.Min(budget.Maximum - total, pod.Capacity - local));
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
        SlimDataBatchOperationResult[] results, SlimDataState state)
    {
        var staged = state.Fork();
        var first = operations[start];
        var mutation = MemoryPackPayload.Deserialize<HttpAdmissionMutation>(first.Value)!;
        string function = mutation.Function;
        var budget = Read(staged.CapturePayload(), function) ?? new();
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
        if (changed)
        {
            Save(staged, function, budget);
            state.Replace(staged.Capture());
        }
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

    private static void Save(SlimDataState state, string function, HttpBudget budget)
    {
        string key = Prefix + function;
        state.KeyValues = budget.Maximum == 0 && budget.Slots.Count == 0 && budget.Awaiting.Count == 0
            ? state.KeyValues.Remove(key)
            : state.KeyValues.SetItem(key, MemoryPackPayload.Serialize(budget));
    }

    private static void ApplyCore(HttpAdmissionMutation m, SlimDataState state, HttpBudget budget,
        long now, SlimDataBatchOperationResult result)
    {
        result.Applied = false;
        if (state.ApplyingTerm != 0 && m.Term != state.ApplyingTerm &&
            m.Action is HttpAdmissionAction.Configure or HttpAdmissionAction.Acquire or HttpAdmissionAction.Dequeue)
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
                    var operation = new SlimDataBatchOperation
                    {
                        Key = "Queue:" + m.Function, NowTicks = now, TransactionId = m.Id,
                        Count = Math.Min(available, m.Count)
                    };
                    operation.ReservedIps = Enumerable.Repeat(pod.Target, operation.Count).ToArray();
                    SlimDataInterpreter.Pop(operation, state, result, budget);
                    var current = state.Queue(operation.Key);
                    foreach (string id in budget.Awaiting.Keys.ToArray())
                        if (current.Find(id) is not { } open || open.RetryQueueElements.IsDefaultOrEmpty ||
                            open.RetryQueueElements[^1].EndTimeStamp != 0)
                            budget.Awaiting.Remove(id);
                    // Expiry can be the only effect of a dequeue.
                    if (result.QueueItems is not { Length: > 0 }) break;
                    foreach (var item in result.QueueItems)
                    {
                        string proof = StreamPublication.HashText(StreamPublication.Token(m.Function,
                            item.Id, item.TryNumber, m.Id));
                        // Persist the dispatch contract independently of later configuration.
                        // A bare hash denotes a committed 202, including older snapshots.
                        budget.Awaiting[item.Id] = Pending + proof;
                        budget.Slots.Add(new("", pod.Incarnation, pod.Target, proof,
                            CountFromTicks: item.LastRetryTimeTicks + item.HttpTimeoutTicks));
                    }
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
                if (!Complete(m, budget, state, now, result)) return;
                break;
            case HttpAdmissionAction.ExpireCallback:
                string key = "Queue:" + m.Function;
                var expired = state.Queue(key);
                if (DeadLetterStateMachine.IsManaged(state, key) ||
                    expired.Find(m.Id) is not { } terminal || !terminal.IsTimeout(now) || !terminal.IsFinished(now) ||
                    m.ProofHash is null || budget.Awaiting.GetValueOrDefault(m.Id) != m.ProofHash ||
                    PendingReturns.Index(budget).Contains(m.Id) || !MatchesProof(m.Function, terminal, m.ProofHash)) return;
                state.SetQueue(key, expired.Remove(m.Id));
                budget.Awaiting.Remove(m.Id);
                result.ElementId = m.Id;
                break;
            case HttpAdmissionAction.ReturnUnsent:
            case HttpAdmissionAction.Callback:
            case HttpAdmissionAction.Response:
                if (m.Action == HttpAdmissionAction.ReturnUnsent &&
                    budget.Slots.Any(s => s.Uncertain && s.Id == m.ProofHash)) return;
                bool completed = Complete(m, budget, state, now, result);
                if (m.Action != HttpAdmissionAction.Callback && m.ProofHash is not null)
                {
                    // A late response settles the transport, but an open strict attempt
                    // must never become eligible for an ID-only legacy callback.
                    if (!completed && budget.Awaiting.GetValueOrDefault(m.Id) == Pending + m.ProofHash &&
                        !IsOpen(state.Queue("Queue:" + m.Function).Find(m.Id), m.Function, m.ProofHash))
                        budget.Awaiting.Remove(m.Id);
                    int attempt = budget.Slots.FindIndex(s => s.Owner.Length == 0 && s.Id == m.ProofHash);
                    if (attempt >= 0)
                    {
                        // An old owner's late response may settle its own slot,
                        // but cannot complete a later attempt of the same job.
                        if (m.Source is "Transport" or "DeliveryTimeout")
                            budget.Slots[attempt] = budget.Slots[attempt] with { Uncertain = true, CountFromTicks = now };
                        else
                            budget.Slots.RemoveAt(attempt);
                    }
                    else if (!completed) return;
                }
                else if (!completed) return;
                break;
            default:
                return;
        }

        result.Applied = true;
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

    internal static void RetireContracts(SlimDataState state, string function, HttpBudget? current = null)
    {
        var budget = current ?? Read(state.CapturePayload(), function);
        if (budget is not { Awaiting.Count: > 0 }) return;
        var queue = state.Queue("Queue:" + function);
        int before = budget.Awaiting.Count;
        foreach (var (id, contract) in budget.Awaiting)
        {
            string proof = contract.StartsWith(Pending, StringComparison.Ordinal) ? contract[Pending.Length..] : contract;
            if (!IsOpen(queue.Find(id), function, proof)) budget.Awaiting.Remove(id);
        }
        if (current is null && before != budget.Awaiting.Count) Save(state, function, budget);
    }

    private const string Pending = "pending:";

    // A timeout cannot distinguish a lost sender from an unsent return blocked
    // before publication. Only an outstanding transport with its pending contract
    // can still be returned. A committed 202 has a bare proof.
    internal sealed class PendingReturns
    {
        private readonly Dictionary<string, string>? _contracts;
        private readonly HashSet<string> _proofs = new(StringComparer.Ordinal);

        private PendingReturns(HttpBudget? budget)
        {
            if (budget is not { Awaiting.Count: > 0 }) return;
            _contracts = budget.Awaiting;
            foreach (var slot in budget.Slots)
                if (!slot.Uncertain && slot.Owner.Length == 0 && slot.Id.Length != 0)
                    _proofs.Add(Pending + slot.Id);
        }

        private static readonly PendingReturns Empty = new(null);
        internal static PendingReturns Index(HttpBudget? budget) =>
            budget is { Awaiting.Count: > 0 } ? new(budget) : Empty;

        internal bool Contains(string id) =>
            _contracts is not null && _contracts.TryGetValue(id, out var contract) && _proofs.Contains(contract);
    }

    internal static bool MatchesProof(string function, QueueElement item, string contract)
    {
        string proof = Proof(function, item);
        return contract == proof || contract == Pending + proof;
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
        if (item.NumberOfTries() > 0 && item.RetryQueueElements[^1].EndTimeStamp == 0)
        {
            string expected = Proof(m.Function, item);
            string? contract = budget.Awaiting.GetValueOrDefault(m.Id);
            bool awaitingCallback = contract == expected;
            bool pending = contract == Pending + expected ||
                budget.Slots.Any(s => s.Owner.Length == 0 && s.Id == expected);
            bool running = item.IsRunning(now);
            if (m.Action == HttpAdmissionAction.Callback)
            {
                // A late legacy success may still settle the original attempt until it is replaced.
                // Strict proofs remain binding even after the annotation is removed.
                if (pending || (awaitingCallback && !running) || (awaitingCallback && m.ProofHash is null && item.NumberOfTries() != 1) ||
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
                budget.Awaiting.Remove(m.Id);
                state.SetQueue(key, queue.Set(item.WithAttempts(item.RetryQueueElements.RemoveAt(item.NumberOfTries() - 1))));
                return true;
            }

            if (m.Action == HttpAdmissionAction.Response && !pending) return false;
            bool awaiting = m.Status == 202;
            // The validated ordinary pop supersedes any older strict callback proof.
            // Transport slots are settled separately, by their own proof.
            if (awaiting && m.Action != HttpAdmissionAction.WorkerResponse) budget.Awaiting[m.Id] = expected;
            else budget.Awaiting.Remove(m.Id);
            if (DeadLetterStateMachine.IsManaged(state, key))
            {
                DeadLetterStateMachine.Apply(new DeadLetterMutation
                {
                    Action = awaiting ? DeadLetterAction.AwaitingCallback : DeadLetterAction.Complete,
                    Function = m.Function, ElementId = m.Id, HttpStatus = m.Status, Source = m.Action == HttpAdmissionAction.Callback ? "Callback" : m.Source, NowTicks = now
                }, state);
                // Managed completion can sweep siblings during a batched mutation.
                if (!awaiting && queue.HasExpired(now)) RetireContracts(state, m.Function, budget);
            }
            else if (!awaiting)
                SlimDataInterpreter.DoListCallbackAsync(new ListCallbackCommand
                {
                    Key = key, NowTicks = now, CallbackElements = [new(m.Id, m.Status)]
                }, state).AsTask().GetAwaiter().GetResult();
            // A late response can settle an old slot without settling the message.
            if (m.Action is HttpAdmissionAction.Response or HttpAdmissionAction.WorkerResponse && state.Queue(key).Find(m.Id) is null)
                result.ElementId = item.Id;
            return true;
        }
        return false;
    }
}
