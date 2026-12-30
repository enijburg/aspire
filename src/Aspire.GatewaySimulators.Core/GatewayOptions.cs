namespace Aspire.GatewaySimulators;

/// <summary>Configuration shared by the standalone gateway runtimes.</summary>
public sealed class GatewayOptions
{
    /// <summary>Absolute HTTP or HTTPS backend address.</summary>
    public string? BackendAddress { get; set; }
    /// <summary>Explicitly allow a plaintext HTTP backend for local testing.</summary>
    public bool AllowInsecureHttpBackend { get; set; }
    /// <summary>PEM server certificate path.</summary>
    public string? ServerCertificate { get; set; }
    /// <summary>PEM server private key path.</summary>
    public string? ServerKey { get; set; }
    /// <summary>Whether the TLS listener requires a client certificate.</summary>
    public bool RequireClientCertificate { get; set; }
    /// <summary>PEM trust anchors for incoming client certificates.</summary>
    public string? TrustedClientCa { get; set; }
    /// <summary>Optional exact client certificate to trust, in addition to chain validation.</summary>
    public string? TrustedClientCertificate { get; set; }
    /// <summary>Optional PEM trust anchors for the HTTPS backend.</summary>
    public string? BackendCa { get; set; }
    /// <summary>Optional PEM client certificate for the backend connection.</summary>
    public string? BackendClientCertificate { get; set; }
    /// <summary>Optional PEM private key for the backend client certificate.</summary>
    public string? BackendClientKey { get; set; }
    /// <summary>Identity header for the synthetic test key.</summary>
    public string? SyntheticKeyHeader { get; set; }
    /// <summary>Comma-separated, case-sensitive synthetic keys; empty permits any valid key.</summary>
    public string? AllowedSyntheticKeys { get; set; }
    /// <summary>Optional supported policy XML file.</summary>
    public string? PolicyFile { get; set; }
    /// <summary>Optional mounted Base64 signing key file resolved by an explicit JWT policy named value.</summary>
    public string? JwtSigningKeyFile { get; set; }
    /// <summary>Path prefix matched by the reverse proxy.</summary>
    public string RoutePrefix { get; set; } = "/";
    /// <summary>Backend activity timeout, in seconds.</summary>
    public int BackendTimeoutSeconds { get; set; } = 30;
}
