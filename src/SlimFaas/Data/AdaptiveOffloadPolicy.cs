using SlimData;
using SlimFaas.Options;

namespace SlimFaas;

/// <summary>One local decision per new submission. Existing queue values and retries never move.</summary>
internal sealed class AdaptiveOffloadPolicy(AdaptiveOffloadOptions settings, Func<string, long> bytes,
    Func<int> members)
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _pressured = new(StringComparer.Ordinal);

    internal long Threshold(string function, long normal)
    {
        // Files admission can prove two independent copies. Keep the inline
        // path when those proofs cannot establish a three-member majority.
        if (!settings.Enabled || members() != 3) return normal;
        lock (_gate)
        {
            long current = bytes(function);
            if (current >= settings.HighBytes) _pressured.Add(function);
            else if (current <= settings.LowBytes) _pressured.Remove(function);
            // The body probe offloads strictly above its threshold.
            return _pressured.Contains(function) ? settings.MinimumBodyBytes - 1 : normal;
        }
    }

    internal void RequireQuorum(int copies)
    {
        if (copies != 2 || members() != 3)
            throw new SlimDataUnavailableException("Adaptive offload requires two persisted copies in a three-node cluster.");
    }
}
