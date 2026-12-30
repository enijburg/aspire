# Aspire.Hosting.ApplicationGatewaySimulator

A standalone, development-only HTTPS reverse proxy built with Kestrel and YARP.
Use the C# Aspire 17 hosting extension from an AppHost targeting .NET 10.

```csharp
using Aspire.Hosting.ApplicationGatewaySimulator;

var gateway = builder.AddApplicationGatewaySimulator(
        "appgw", dockerBuildContext: repositoryRoot)
    .WithBackend(backend.GetEndpoint("https"))
    .WithServerCertificate("certs/server.pem", "certs/server.key")
    .WithMutualTls()
    .WithTrustedClientCa("certs/client-ca.pem")
    .WithSyntheticKeyHeader()
    .WithBackendTrust("certs/backend-ca.pem")
    .WithBackendClientCertificate("certs/peer.pem", "certs/peer.key")
    .WithExternalHttpsEndpoint()
    .WaitFor(backend);
```

All certificate and key arguments are paths relative to the AppHost directory
(or absolute paths); files are mounted individually and read-only. Configure
the certificate and key explicitly. No certificate bypass is used on either hop.
When using an Aspire container endpoint as the backend, its server certificate
must match the resolved container-network DNS name (for example,
`backend.dev.internal`). The same requirement applies to the gateway certificate
when another container uses the gateway's Aspire HTTPS endpoint.
HTTPS is required by default. A plaintext HTTP backend requires the explicit
local-test opt-in `WithInsecureHttpBackend()` and cannot use backend TLS options.

The optional synthetic identity is read from exactly one X.500 subject serialNumber
attribute. It is an arbitrary test identifier consisting of ASCII letters, digits,
dash, underscore or period, up to 128 characters. Enabling the header requires
client mTLS. Any caller-supplied value of that header is removed, and the trusted
value replaces it. Invalid, missing and ambiguous values are denied. Inbound
certificates are validated against the specified CA, with client-authentication EKU
required. An optional exact peer certificate can also be pinned.

The separate, HTTP health listener serves only GET /health and cannot reach the
data plane. The HTTPS listener is proxyless to preserve TLS termination in Kestrel.
Only the HTTPS data plane is marked external by `WithExternalHttpsEndpoint`.
Aspire endpoint visibility is not a security boundary.

Additional options: `WithRoutePrefix`, `WithBackendTimeout`,
`WithTrustedClientCertificate`, and `WithBackendTrust`.

## Build and reuse

In a checkout the `dockerBuildContext` parameter builds the image from the
repository Dockerfile. For other applications, first build and tag the image
from the repository root:

```shell
docker build -f src/Aspire.ApplicationGatewaySimulator/Dockerfile -t aspire-application-gateway-simulator:0.1.0 .
dotnet pack src/Aspire.Hosting.ApplicationGatewaySimulator/Aspire.Hosting.ApplicationGatewaySimulator.csproj -c Release
```

The hosting project is independently packable. The package and default image tag
are derived from GatewaySimulatorVersion in Directory.Build.props. No image is published by this
feature; without a build context the integration uses the locally tagged image.

## Limits

The original profile is a test-only behavioral implementation with one destination and one path
prefix. The optional named v2 profile below extends that model; neither is a complete Application Gateway or WAF emulator. Short-lived test
certificates are used without online revocation checks. For production
conformance, run separate tests against the actual deployed gateway.
See the [playground](../../playground/GatewaySimulation/README.md).

## Azure v2 behavioral compatibility

The original single-backend API remains unchanged, including optional local
peer-certificate authentication. That profile is intentionally stricter than
Azure: Azure Application Gateway does **not** present a client certificate to
its backend. Select the new v2 profile explicitly using
`WithAzureCompatibility()`, or configure a named topology. In Azure mode,
backend client certificates and exact incoming leaf pins are rejected. The
legacy profile is retained for isolated test chains, not Azure conformance.

A named topology maps to Azure concepts without introducing APIM-specific
policy execution. For example (all names are synthetic):

```csharp
var gateway = builder.AddApplicationGatewaySimulator("gateway", dockerBuildContext: repositoryRoot)
    .WithAzureCompatibility()
    .WithListener("secure", "certs/gateway.pem", "certs/gateway.key",
        ["api.synthetic.test"], authentication: "Strict")
    .WithListenerTrust("secure", "certs/client-ca.pem", verifyIssuerDn: true)
    .WithListener("optional", "certs/gateway.pem", "certs/gateway.key",
        ["optional.synthetic.test"], authentication: "Passthrough")
    .WithBackendDestination("primary", "instance-a", backendA.GetEndpoint("https"))
    .WithBackendDestination("primary", "instance-b", backendB.GetEndpoint("https"))
    .WithBackendDestination("secondary", "instance-b", backendB.GetEndpoint("https"))
    .WithBackendSettings("standard", sniName: "backend.synthetic.test", probe: "ready")
    .WithBackendSettingsTrust("standard", "certs/backend-ca.pem")
    .WithHealthProbe("ready", "/health/ready", host: "backend.synthetic.test",
        intervalSeconds: 2, unhealthyThreshold: 2)
    .WithRewriteRuleSet("identity", "synthetic-rewrite.json")
    .WithRoutingRule("secure-rule", "secure", 10, "primary", "standard", "identity")
    .WithPathRule("secure-rule", 10, ["/secondary/*"], "secondary", "standard")
    .WithRoutingRule("optional-rule", "optional", 20, "primary", "standard")
    .WithExternalHttpsEndpoint()
    .WaitFor(backendA)
    .WaitFor(backendB);
```

All file mounts are read-only. By default HTTPS listeners share port 8443;
additional ports require `WithGatewayListenerEndpoint`. Listeners on a
shared port must agree on frontend HTTP/2. Their SNI selects the certificate
and authentication profile; a different HTTP Host cannot change that profile.
Set minimum TLS to 1.2 or 1.3. Strict mode requires the configured client CA,
optionally checks the immediate issuer, and rejects unauthenticated requests
before routing (HTTP 400 where negotiation permits an HTTP response).
Passthrough requests a certificate but does not validate it; forwarded
certificate values are not trusted identities.

Named rules use unique priorities (1–20000, lower first); path patterns
are case-insensitive, ordered, and support exact paths and terminal
wildcards. The default pool/settings is optional; unmatched paths without
a default return 404. Host selection can be Preserve (default),
BackendAddress or Override. Independent SNI is supported without relaxing
hostname verification. Backend settings may specify a path override,
trusted CA, custom probe, and timeout (default 20 seconds to response
headers). Backend traffic is HTTP/1.1. Backend pools select healthy members
round-robin. Probes start unhealthy, use GET / with 200–399 accepted by
default, and support custom protocol, port, host, path, status ranges and
body substring, timeout, interval and consecutive-fail threshold. All
unhealthy destinations yield 502; response deadline yields 504.

`WithGatewayConfiguration(path)` is an alternative read-only JSON
topology. Its object names correspond to the fluent methods:
`Listeners`, `BackendPools` (`Destinations` mapping names to absolute
URLs), `BackendSettings`, `RoutingRules` (ordered `Paths`), `HealthProbes`,
and `RewriteRuleFiles`. Absolute certificate paths refer to the container;
use the mounting extensions for local certificate/key files and endpoint
references for dynamic Aspire addresses. Do not mix named topology
configuration with the old global listener/backend setters.

### Rewrite rule sets

A rewrite set is a JSON object with ordered `rules`. It supports conditional
matching with a bounded non-backtracking .NET regular-expression subset,
case-insensitive matching, negation, numbered captures, header set/delete
(`null` deletes), and path/query replacement. For example:

```json
{
  "rules": [
    {
      "sequence": 10,
      "conditions": [
        {
          "variable": "var_client_certificate_subject",
          "pattern": "(synthetic-[a-z]+)"
        }
      ],
      "requestHeaders": {
        "X-Synthetic-Identity": "{var_client_certificate_subject_1}",
        "X-Synthetic-Verification": "{var_client_certificate_verification}"
      }
    },
    {
      "sequence": 20,
      "conditions": [{"variable": "var_uri_path", "pattern": "^/switch$"}],
      "path": "/secondary/example",
      "query": "synthetic=1",
      "reevaluatePathMap": true
    },
    {
      "sequence": 30,
      "responseHeaders": {"X-Synthetic-Response": "rewritten"}
    }
  ]
}
```

Supported variable references use `var_` for server variables and
`http_req_` / `http_resp_` for headers. Certificate variables include
the subject, issuer, serial, SHA-1 fingerprint, validity dates, PEM and
verification status. The PEM is flattened to a single line for HTTP header
safety. Other supported server variables include original URI/path/query,
host, client IP, request method, and TLS enabled. Request actions cannot
depend on response conditions. Path-map re-evaluation is bounded and cycles
fail closed. The original URI and original host remain available after
rewrite. Incoming caller-provided certificate-derived target headers, the
dedicated synthetic key, and generated forwarding headers are removed
before trusted replacement. Hop-by-hop headers, Host, content length,
the dedicated synthetic key and the gateway trace ID cannot be rewritten.
Use `WithSyntheticKeyHeader` for exactly-one-attribute validation; a regex
capture alone is not equivalent to that validation.

The v2 profile creates Azure-style forwarding headers (including original
URL/host, client address/port and gateway trace ID) and correlates the trace
ID with OpenTelemetry. It replaces caller-supplied forwarding metadata
rather than trusting a forwarded chain; the port is the actual local
listener port, which may differ from Aspire's published host port.

### Deliberate limits

This is not a full Azure implementation. Strict certificate checks use the
existing explicit development CA trust path; online OCSP is not simulated.
The development-only profile preserves older outgoing mTLS behavior.
The v2 model supports HTTPS data listeners (HTTP backend is opt-in).
Wildcard host matching is limited to leading `*.`; probe body scanning is
bounded to 64 KiB of text. Azure exact PEM formatting, all RE2 constructs,
multi-instance probe timing, JA4, WAF and infrastructure behavior are not
claimed. Verify deployment-specific TLS/status behavior on the actual
gateway. Azure compatibility mode is opt-in to preserve existing callers.
