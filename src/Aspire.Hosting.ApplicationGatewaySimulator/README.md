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

This is a test-only behavioral implementation with one destination and one path
prefix, not a complete Application Gateway or WAF emulator. Short-lived test
certificates are used without online revocation checks. For production
conformance, run separate tests against the actual deployed gateway.
See the [playground](../../playground/GatewaySimulation/README.md).
