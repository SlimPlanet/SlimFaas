namespace SlimFaasMcp.Configuration;

/// <summary>TLS policy for OpenAPI downloads and calls to upstream tools.</summary>
public sealed class UpstreamTlsOptions
{
    public const string SectionName = "UpstreamTls";

    public bool ValidateServerCertificate { get; set; }
}
