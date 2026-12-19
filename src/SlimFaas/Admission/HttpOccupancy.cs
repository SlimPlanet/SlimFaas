using SlimData;
using SlimData.Commands;

namespace SlimFaas;

// Read the same committed charges for routing and scaling. Until its deadline
// a queued attempt owns the slot. An unresolved transport takes over afterwards.
internal readonly record struct HttpOccupancy(
    int Reserved, IReadOnlyDictionary<string, int>? Slots, IReadOnlyDictionary<string, int>? Streams,
    IndexedQueue Queue, long Now)
{
    internal static HttpOccupancy Capture(SlimDataPayload payload, string function, HttpBudget? budget, long now)
    {
        int reserved = 0;
        var streams = payload.Hashsets is null ? null : DurableStreamStore.CountRunning(payload, function, out reserved);
        Dictionary<string, int>? slots = null;
        if (budget is not null)
        {
            foreach (var slot in budget.Slots)
            {
                if (!slot.CountsAt(now)) continue;
                reserved++;
                slots ??= new(StringComparer.Ordinal);
                slots[slot.Incarnation] = slots.GetValueOrDefault(slot.Incarnation) + 1;
            }
        }
        return new(reserved, slots, streams, payload.Queue("Queue:" + function), now);
    }

    // The queue worker may already have a newer list of running reservations.
    internal int Total(int queued = 0) => Reserved + Math.Max(queued, Queue.Running(Now));

    internal int OnPod(string uid, string target, int queued = 0) =>
        (Slots?.GetValueOrDefault(uid) ?? 0) + (Streams?.GetValueOrDefault(target) ?? 0) +
        Math.Max(queued, Queue.Running(Now, target));
}
