# Aspire.Hosting.ApiManagementSimulator

A standalone, development-only API gateway based on Kestrel, YARP and a
strict subset of inbound API policies. There is no dependency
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
Only matched data-plane routes execute policies; unmatched paths do not consume quota.
HTTPS backends are mandatory unless explicitly opted into local HTTP with
`WithInsecureHttpBackend()`.

| Element | Supported behavior |
| --- | --- |
| check-header | Required literal header, optional literal values, explicit error status/message and ignore-case |
| set-header | Literal override/delete or mapping from the authenticated ingress identity to a different backend header; source and transport headers stay protected |
| set-backend-service | A single static base-url, before other inbound policies; must agree with an explicit backend |
| rewrite-uri | Literal path with optional query retention, no templates |
| return-response | An error status and optional single-line literal response body |
| validate-jwt | Signed JWT, explicit trusted signing keys, issuer, audience, lifetime, required claims and validated token variable |
| rate-limit-by-key | Local sliding-window throttling, keyed counters, HTTP 429 and Retry-After |

Unsupported elements, attributes, expressions and protected header rewrites fail
configuration rather than being ignored. The simulator does not implement the
full APIM policy engine, general expression evaluation, subscription management,
or multiple APIs/backends.

### Mapping the authenticated identity to a backend header

The Application Gateway simulator replaces the incoming synthetic identity
header with the certificate-derived value. APIM validates the sending peer and
the single source header before executing policies. The following inbound
policy maps that trusted value to the backend's own header contract:

```xml
<set-header name="X-Backend-Key" exists-action="override">
  <value>@(context.Request.Headers.GetValueOrDefault("X-Synthetic-Key", ""))</value>
</set-header>
```

The source name must match the name passed to WithRequiredSyntheticKey.
Mapping supports one value and override only, and removes all existing
destination values to prevent injection. The protected source remains
unchanged. Missing, malformed or duplicate source values fail closed with
HTTP 403; a caller-supplied destination value is never used. Using a different
untrusted source, mixing literal and dynamic values, or targeting protected
or transport headers fails at configuration time. This is a narrow APIM
expression subset, not a general C# interpreter.

### JWT validation

Use the APIM XML format. Pass the RSA public modulus and exponent as Base64url
values (RS256), or supply a Base64-encoded, at least 256-bit development key
(HS256) as the text of a key element. Never commit signing secrets. Multiple
keys and optional key IDs support static key rollover. Issuer and audience
must be explicit, tokens must be signed and expiring, and optional required
claims support match="all"/"any" and a literal separator. A validated token
variable is request-local and cannot be populated from an unverified token.

```xml
<validate-jwt header-name="Authorization" require-scheme="Bearer"
              output-token-variable-name="jwt">
  <issuer-signing-keys>
    <key n="PUBLIC_RSA_MODULUS_BASE64URL" e="AQAB" />
  </issuer-signing-keys>
  <audiences><audience>test-api</audience></audiences>
  <issuers><issuer>test-issuer</issuer></issuers>
  <required-claims>
    <claim name="scope" match="all" separator=" ">
      <value>read</value>
    </claim>
  </required-claims>
</validate-jwt>
<rate-limit-by-key calls="5" renewal-period="60"
                  counter-key='@(((Jwt)context.Variables["jwt"]).Claims.GetValueOrDefault("sub", ""))'
                  remaining-calls-header-name="X-RateLimit-Remaining" />
```

Replace the placeholder modulus with a real development public key. An invalid
JWT stops execution with HTTP 401 by default; the response never contains
validation exceptions. A custom error code/message and clock skew (0–300
seconds) are supported. A custom token header may contain a raw JWT.
OpenID discovery/JWKS retrieval, encrypted JWTs, certificate entity lookup,
and the separate validate-azure-ad-token policy are not implemented.

### Shared development JWT authority

Mount a private signing-key file using `WithJwtSigningKeyFile(path)`, and specify
`<key>{{dev-jwt-signing-key}}</key>` in the issuer-signing-keys section. The
simulator resolves this one named value at startup; it does not interpolate
arbitrary variables. Missing or invalid keys fail closed. The file is read-only
inside the container; its content is never included in the policy XML or AppHost
resource configuration. Use matching issuer, audience and claim requirements.

For an existing Aspire.Hosting.DevJwt authority, export the key into a private
temporary directory:

```csharp
var authority = builder.AddSharedDevJwtAuthority();
var privateDirectory = Directory.CreateTempSubdirectory("dev-jwt-");
try
{
    var keyPath = authority.ExportSigningKeyFile(privateDirectory.FullName);
    apim.WithJwtSigningKeyFile(keyPath);
    await builder.Build().RunAsync();
}
finally
{
    privateDirectory.Delete(recursive: true);
}
```

Ensure the temporary directory is private to the local developer, especially
when relying on inherited Windows ACLs. The
HS256 shared key permits signing as well as validation, so use only for local
development, never production. The issued bearer token and signing key are
no longer displayed in the authority's custom resource snapshot.

### Rate limiting

Supported counter keys:

- A literal global or logical key.
- `@(context.Request.IpAddress)` (the immediate peer's IP, not the original
  client IP through a preceding gateway).
- `@(context.Request.Headers.GetValueOrDefault("X-Synthetic-Key", ""))` using
  the configured, authenticated synthetic identity header only.
- `@(((Jwt)context.Variables["jwt"]).Claims.GetValueOrDefault("sub", ""))`
  using a single claim from a previously validated token variable.

Unrecognized expressions are rejected at startup; arbitrary C# expressions
are not executed. Missing or ambiguous keys fail with HTTP 400. Each policy
instance uses an exact, thread-safe in-memory sliding window; calls must be
1–10000 and renewal-period 1–300 seconds. A rejected request receives HTTP
429 and Retry-After (or the configured replacement header). Optional
remaining and total call headers report the post-admission counter.
Counters are per simulator process and reset when restarted; separate policy
instances have separate counters. Live partition count is capped at 1024;
expired counters are reaped, and new partitions fail with HTTP 503 at capacity.
Requests count when admitted by the rate limit policy, regardless of downstream
outcome. Order authentication policies before rate limiting to avoid consuming
authenticated quota on failed authentication. This intentionally does not
simulate Azure's distributed throttling approximation, subscription-scoped
rate-limit, increment conditions, or arbitrary policy variables.

## Observability

Each executed policy produces an activity, execution counter and duration
histogram under Aspire.ApiManagementSimulator.Policies. Tags contain only the
bounded policy name, outcome and rejected response status; no token, synthetic
key, counter key or claims are emitted by the policy telemetry.

## Build and reuse

Supply the repository root as the optional `dockerBuildContext` for Aspire to
build the image, or build it locally first:

```shell
docker build -f src/Aspire.ApiManagementSimulator/Dockerfile -t aspire-api-management-simulator:0.1.0 .
dotnet pack src/Aspire.Hosting.ApiManagementSimulator/Aspire.Hosting.ApiManagementSimulator.csproj -c Release
```

Package versions and default local image tags share GatewaySimulatorVersion in
Directory.Build.props. CI builds the images, packs both hosting integrations and
compiles an external package consumer without project references.
No image is published by this feature. The package can be packed independently.
Online certificate revocation is not simulated. Use actual Azure API Management
for production conformance tests.
See the [playground](../../playground/GatewaySimulation/README.md).
