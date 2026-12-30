# Aspire.Hosting.ApiManagementSimulator

A standalone, development-only API gateway based on Kestrel, YARP and a
strict, literal-only subset of inbound API policies. There is no dependency
on the Application Gateway simulator.

```csharp
using Aspire.Hosting.ApiManagementSimulator;

var apim = builder.AddApiManagementSimulator(
        "apim", dockerBuildContext: repositoryRoot)
    .WithBackend(backend.GetEndpoint("https"))
    .WithServerCertificate("certs/server.pem", "certs/server.key")
    .WithMutualTls()
    .WithTrustedClientCa("certs/peer-ca.pem")
    .WithTrustedClientCertificate("certs/trusted-peer.pem")
    .WithRequiredSyntheticKey()
    .WithAllowedSyntheticKeys("synthetic-alpha", "synthetic-beta")
    .WithBackendTrust("certs/backend-ca.pem")
    .WithBackendClientCertificate("certs/peer.pem", "certs/peer.key")
    .WithRoutePrefix("/api")
    .WithPolicyFile("policies.xml")
    .WaitFor(backend);
```

The synthetic key option requires inbound mTLS and an exact pinned client leaf
in addition to CA validation. Exactly one well-formed key header is accepted.
An optional case-sensitive allowlist limits the accepted identities. The trusted
peer is responsible for authenticating its original client before supplying the
identity. A different certificate from the same CA is not accepted. The backend
can similarly require the API gateway's own TLS client certificate.

The simulator can instead run as a regular HTTPS reverse proxy without the
synthetic key option. Configure an explicit server certificate and key.
The HTTP health endpoint serves only GET /health; it cannot route API calls.
Certificate paths are mounted individually and read-only.
When using Aspire container endpoints, server certificates must match the resolved
container-network DNS names (for example, `apim.dev.internal` for this gateway
and `backend.dev.internal` for the backend). Hostname validation remains enabled.

## Supported policy subset

A policy document has a `policies` root and optional inbound, backend,
outbound and on-error sections. Only inbound policies are evaluated.
Empty sections and an empty `base` element are allowed (no inherited scopes).

| Element | Supported behavior |
| --- | --- |
| check-header | Required literal header, optional literal values, explicit error status/message and ignore-case |
| set-header | Literal override or delete, excluding the synthetic identity and transport headers |
| set-backend-service | A single static base-url, before other inbound policies; must agree with an explicit backend |
| rewrite-uri | Literal path with optional query retention, no templates |
| return-response | An error status and optional single-line literal response body |

Unsupported elements, attributes, expressions and protected header rewrites fail
configuration rather than being ignored. The simulator does not implement the
full APIM policy engine, nested expressions, authorization tokens, rate limiting,
subscription management, or multiple APIs/backends.

## Build and reuse

Supply the repository root as the optional `dockerBuildContext` for Aspire to
build the image, or build it locally first:

```shell
docker build -f src/Aspire.ApiManagementSimulator/Dockerfile -t aspire-api-management-simulator:0.1.0 .
dotnet pack src/Aspire.Hosting.ApiManagementSimulator/Aspire.Hosting.ApiManagementSimulator.csproj -c Release
```

No image is published by this feature. The package can be packed independently.
Online certificate revocation is not simulated. Use actual Azure API Management
for production conformance tests.
See the [playground](../../playground/GatewaySimulation/README.md).
