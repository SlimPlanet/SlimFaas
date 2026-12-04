namespace SlimFaasMcp;

internal static partial class ProgramLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "SlimFaasMcp accepts untrusted HTTPS certificates for OpenAPI downloads and tool calls. Set UpstreamTls:ValidateServerCertificate to true to verify upstream identities.")]
    internal static partial void LogUpstreamTlsVerificationDisabled(this ILogger logger);
}
