namespace SlimFaas.Options;

/// <summary>Per-function watermarks in serialized queue bytes. Zero high watermark disables the policy.</summary>
public sealed class AdaptiveOffloadOptions
{
    public long HighBytes { get; set; }
    public long LowBytes { get; set; }
    public long MinimumBodyBytes { get; set; } = 64 * 1024;
    internal bool Enabled => HighBytes > 0;

    internal bool Valid(long threshold) =>
        HighBytes == 0 && LowBytes == 0 ||
        LowBytes >= 0 && HighBytes > LowBytes && MinimumBodyBytes >= 64 * 1024 && MinimumBodyBytes <= threshold;
}
