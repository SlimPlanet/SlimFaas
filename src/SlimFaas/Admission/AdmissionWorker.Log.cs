namespace SlimFaas;

internal static partial class AdmissionWorkerLog
{
    [LoggerMessage(Level = LogLevel.Debug, Message = "Admission synchronization interrupted. Retrying with a full snapshot.")]
    internal static partial void LogAdmissionSyncFailed(this ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Accepted an unambiguous first-attempt callback without SlimFaas-Producer-Token for {Function}. Forward the header for retries.")]
    internal static partial void LogLegacyCallback(this ILogger logger, string function);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Holding an uncertain HTTP reservation for {Function} on {Pod}.")]
    internal static partial void LogUncertainReservation(this ILogger logger, string function, string pod);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unsent job {Job} attempt {Attempt} for {Function} could not be returned because its proof is no longer current")]
    internal static partial void LogUnsentAttemptRejected(this ILogger logger, string function, string job, int attempt);
}
