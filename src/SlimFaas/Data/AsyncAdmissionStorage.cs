using SlimData.ClusterFiles;

namespace SlimFaas;

// Subscribe before the first enumeration. A concurrent delete or repair wins over a stale directory entry.
internal sealed class AsyncAdmissionStorage(AsyncAdmissionGate admission, IFileRepository repository) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (repository is not DiskFileRepository disk) return;
        disk.CurrentBodyChanged += admission.BodyChanged;
        try
        {
            var root = new DirectoryInfo(disk.BodyDirectory);
            bool scanned = false;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            do
            {
                try
                {
                    if (!scanned)
                    {
                        foreach (var file in root.EnumerateFiles("*.bin"))
                        {
                            stoppingToken.ThrowIfCancellationRequested();
                            string name = Path.GetFileNameWithoutExtension(file.Name);
                            if (name.Contains('.', StringComparison.Ordinal)) continue;
                            try { admission.ExistingBody(Base64UrlCodec.Decode(name), file.Length); }
                            catch (FileNotFoundException) { }
                            catch (FormatException) { }
                        }
                        scanned = true;
                    }
                    admission.StorageSample(new DriveInfo(root.FullName).AvailableFreeSpace);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    admission.StorageSample(null);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        finally
        {
            disk.CurrentBodyChanged -= admission.BodyChanged;
            admission.StorageSample(null);
        }
    }
}
