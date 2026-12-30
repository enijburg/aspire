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
    /// <summary>Optional explicit method/path operations with inherited or local policy files.</summary>
    public Dictionary<string, PolicyOperationOptions> PolicyOperations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Named forwarding destinations, sharing the configured backend TLS settings.</summary>
    public Dictionary<string, string> PolicyBackends { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Read-only reusable policy fragments.</summary>
    public Dictionary<string, string> PolicyFragments { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>API registrations, each with a path prefix and optional policy and backend.</summary>
    public Dictionary<string, PolicyApiOptions> PolicyApis { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Product policy files selected through explicit API registration, not request headers.</summary>
    public Dictionary<string, string> PolicyProducts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Optional mounted Base64 signing key file resolved by an explicit JWT policy named value.</summary>
    public string? JwtSigningKeyFile { get; set; }
    /// <summary>Nonsecret policy named values.</summary>
    public Dictionary<string, string> NamedValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Mounted secret named-value files.</summary>
    public Dictionary<string, string> NamedValueFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Explicitly registered local JSON schema files for content validation.</summary>
    public Dictionary<string, string> PolicySchemaFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Optional default schema identifier when a validate-content rule omits schema-id.</summary>
    public string? DefaultPolicySchema { get; set; }
    /// <summary>Explicit allowed secondary HTTP origins and path prefixes.</summary>
    public Dictionary<string, string> PolicyEndpoints { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Explicitly allow plaintext secondary HTTP for local tests.</summary>
    public bool AllowInsecurePolicyHttp { get; set; }
    /// <summary>CA bundle for policy requests, independent of the forwarding backend.</summary>
    public string? PolicyRequestCa { get; set; }
    /// <summary>Optional client certificate for policy requests.</summary>
    public string? PolicyRequestCertificate { get; set; }
    /// <summary>Optional client private key for policy requests.</summary>
    public string? PolicyRequestKey { get; set; }
    /// <summary>Simulated API, operation, product and subscription identifiers.</summary>
    public Dictionary<string, string> PolicyMetadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Explicit development-only issuer of simulated managed identity tokens.</summary>
    public string? ManagedIdentityIssuer { get; set; }
    /// <summary>Simulated managed identity subject.</summary>
    public string? ManagedIdentitySubject { get; set; }
    /// <summary>Comma-separated allowed development token audiences.</summary>
    public string? ManagedIdentityAudiences { get; set; }
    /// <summary>Optional independently mounted signing key for simulated managed identity.</summary>
    public string? ManagedIdentitySigningKeyFile { get; set; }
    /// <summary>Path prefix matched by the reverse proxy.</summary>
    public string RoutePrefix { get; set; } = "/";
    /// <summary>Backend activity timeout, in seconds.</summary>
    public int BackendTimeoutSeconds { get; set; } = 30;
}


/// <summary>Method, path template and optional local policy XML for a simulator operation.</summary>
public sealed class PolicyOperationOptions
{
    /// <summary>The HTTP method of the operation.</summary>
    public string Method { get; set; } = "";
    /// <summary>Absolute request path with optional single-segment named parameters.</summary>
    public string Path { get; set; } = "";
    /// <summary>Optional API registration to which this operation belongs.</summary>
    public string? ApiId { get; set; }
    /// <summary>Read-only policy XML file; omitted sections inherit the parent policy.</summary>
    public string? PolicyFile { get; set; }
}


/// <summary>Explicit synthetic API registration.</summary>
public sealed class PolicyApiOptions
{
    /// <summary>Absolute prefix that must contain every registered operation.</summary>
    public string PathPrefix { get; set; } = "";
    /// <summary>Optional API-local read-only policy file.</summary>
    public string? PolicyFile { get; set; }
    /// <summary>Optional named default backend.</summary>
    public string? BackendId { get; set; }
    /// <summary>Optional statically selected synthetic product.</summary>
    public string? ProductId { get; set; }
}
