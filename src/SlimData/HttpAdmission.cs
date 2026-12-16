using MemoryPack;
using SlimData.Commands;

namespace SlimData;

public enum HttpAdmissionAction : byte { Configure, Acquire, Release, Dequeue, Response, Callback, Uncertain, ReturnUnsent }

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
    long CountFromTicks = 0);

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
            if (slot.Id.Length == 0 || slot.CountFromTicks > now) continue;
            total++;
            if (slot.Incarnation == pod.Incarnation) local++;
        }
        return Math.Max(0, Math.Min(budget.Maximum - total, pod.Capacity - local));
    }

    internal static void Apply(HttpAdmissionMutation m, SlimDataState state, long now, SlimDataBatchOperationResult result)
    {
        // Use the replicated entry, never a follower's local clock. A command
        // retried against a different leader cannot recreate an older grant.
        result.Applied = false;
        if (state.ApplyingTerm != 0 && m.Term != state.ApplyingTerm &&
            m.Action is HttpAdmissionAction.Configure or HttpAdmissionAction.Acquire or HttpAdmissionAction.Dequeue)
            return;
        // Publish queue changes, callback proofs and permits as a single snapshot.
        if (m.Action is HttpAdmissionAction.Dequeue or HttpAdmissionAction.Callback or
            HttpAdmissionAction.Response or HttpAdmissionAction.ReturnUnsent)
        {
            var staged = DeadLetterStateMachine.StageQueue(state, "Queue:" + m.Function);
            ApplyCore(m, staged, now, result);
            if (result.Applied) state.Replace(staged.Capture());
        }
        else ApplyCore(m, state, now, result);
    }

    private static void ApplyCore(HttpAdmissionMutation m, SlimDataState state, long now, SlimDataBatchOperationResult result)
    {
        var payload = state.CapturePayload();
        var budget = Read(payload, m.Function) ?? new();
        string key = Prefix + m.Function;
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
                budget.Slots.RemoveAll(s => s.Id.Length == 0 || m.Retired.Contains(s.Incarnation));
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
                    // Preserve the original retry deadline even when capacity
                    // was unavailable for longer than the entire backoff.
                    if (!DeadLetterStateMachine.IsManaged(state, operation.Key) &&
                        state.Queues.TryGetValue(operation.Key, out var queue))
                        foreach (var item in queue)
                            if (item.IsTimeout(now))
                            {
                                var last = item.RetryQueueElements[^1];
                                last.EndTimeStamp = last.StartTimeStamp + item.HttpTimeoutTicks;
                                last.HttpCode = 504;
                            }
                    SlimDataInterpreter.Pop(operation, state, result);
                    if (result.QueueItems is not { Length: > 0 }) return;
                    foreach (var item in result.QueueItems)
                    {
                        budget.Awaiting.Remove(item.Id);
                        string proof = StreamPublication.HashText(StreamPublication.Token(m.Function,
                            item.Id, item.TryNumber, m.Id));
                        budget.Slots.Add(new("", pod.Incarnation, pod.Target, proof,
                            CountFromTicks: item.LastRetryTimeTicks + item.HttpTimeoutTicks));
                    }
                }
                else
                {
                    if (budget.Slots.Any(s => s.Id == m.Id)) return;
                    Acquire(budget, pod, m, available);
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
            case HttpAdmissionAction.ReturnUnsent:
            case HttpAdmissionAction.Callback:
            case HttpAdmissionAction.Response:
                bool completed = Complete(m, budget, state, now);
                if (m.Action != HttpAdmissionAction.Callback && m.ProofHash is not null)
                {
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

        if (budget.Awaiting.Count > 0)
        {
            var queue = state.Queues.GetValueOrDefault("Queue:" + m.Function);
            foreach (string id in budget.Awaiting.Keys.ToArray())
                if (queue.IsDefaultOrEmpty || !queue.Any(e => e.Id == id && e.IsRunning(now)))
                    budget.Awaiting.Remove(id);
        }
        state.KeyValues = budget.Maximum == 0 && budget.Slots.Count == 0 && budget.Awaiting.Count == 0
            ? state.KeyValues.Remove(key)
            : state.KeyValues.SetItem(key, MemoryPackPayload.Serialize(budget));
        result.Applied = true;
    }

    private static void Acquire(HttpBudget budget, PodBudget pod, HttpAdmissionMutation m, int available)
    {
        var slot = new HttpSlot(m.Owner, pod.Incarnation, pod.Target, m.Id);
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

    private static bool Complete(HttpAdmissionMutation m, HttpBudget budget, SlimDataState state, long now)
    {
        string key = "Queue:" + m.Function;
        if (!state.Queues.TryGetValue(key, out var queue)) return false;
        foreach (var item in queue)
        {
            if (item.Id != m.Id || !item.IsRunning(now)) continue;
            string expected = StreamPublication.HashText(StreamPublication.Token(m.Function, m.Id,
                item.GetTryNumber(), item.RetryQueueElements[^1].IdTransaction));
            if (m.Action == HttpAdmissionAction.Callback)
            {
                if (budget.Awaiting.GetValueOrDefault(m.Id) != expected ||
                    (m.ProofHash is null ? item.NumberOfTries() != 1 : m.ProofHash != expected))
                    return false;
            }
            else if (m.ProofHash != expected || budget.Awaiting.ContainsKey(m.Id)) return false;

            if (m.Action == HttpAdmissionAction.ReturnUnsent)
            {
                item.RetryQueueElements = item.RetryQueueElements.RemoveAt(item.NumberOfTries() - 1);
                return true;
            }

            bool awaiting = m.Status == 202;
            if (awaiting) budget.Awaiting[m.Id] = expected;
            else budget.Awaiting.Remove(m.Id);
            if (DeadLetterStateMachine.IsManaged(state, key))
                DeadLetterStateMachine.Apply(new DeadLetterMutation
                {
                    Action = awaiting ? DeadLetterAction.AwaitingCallback : DeadLetterAction.Complete,
                    Function = m.Function, ElementId = m.Id, HttpStatus = m.Status, Source = m.Source, NowTicks = now
                }, state);
            else if (!awaiting)
                SlimDataInterpreter.DoListCallbackAsync(new ListCallbackCommand
                {
                    Key = key, NowTicks = now, CallbackElements = [new(m.Id, m.Status)]
                }, state).AsTask().GetAwaiter().GetResult();
            return true;
        }
        return false;
    }
}
