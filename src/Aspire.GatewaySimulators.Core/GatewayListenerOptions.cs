namespace Aspire.GatewaySimulators;

/// <summary>Certificate and authentication settings for a dedicated HTTPS data listener.</summary>
public class GatewayListenerOptions
{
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
}
