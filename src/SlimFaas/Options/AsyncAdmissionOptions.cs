namespace SlimFaas.Options;

/// <summary>Local high watermarks for new async submissions. Zero disables a budget.</summary>
public sealed class AsyncAdmissionOptions
{
    public int MaxQueueMessages { get; set; }
    public long MaxQueueBytes { get; set; }
    public long MaxFileBytes { get; set; }
    public long MinFreeDiskBytes { get; set; }
    public int ResumePercent { get; set; } = 75;

    internal bool QueueEnabled => MaxQueueMessages > 0 || MaxQueueBytes > 0;
    internal bool FilesEnabled => MaxFileBytes > 0 || MinFreeDiskBytes > 0;
    internal bool Enabled => QueueEnabled || FilesEnabled;
    internal bool Valid => MaxQueueMessages >= 0 && MaxQueueBytes >= 0 && MaxFileBytes >= 0 &&
                           MinFreeDiskBytes >= 0 && ResumePercent is > 0 and < 100;
}
