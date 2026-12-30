# Aspire.Hosting.ApiManagementSimulator

A standalone, development-only API gateway based on Kestrel, YARP and a
strict subset of API policies. There is no dependency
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
outbound and on-error sections. All four stages are supported; a normal backend
response (including HTTP errors) executes outbound policies, whereas transport and
policy-execution failures enter on-error. A short-circuit return-response skips the
remaining stages. Empty sections and an empty `base` element are allowed; child scopes inherit as documented below.
Only matched data-plane routes execute policies; unmatched paths do not consume quota.
HTTPS backends are mandatory unless explicitly opted into local HTTP with
`WithInsecureHttpBackend()`.

| Element | Supported behavior |
| --- | --- |
| check-header | Required literal header, optional literal values, explicit error status/message and ignore-case |
| set-header | Request/response override, delete, literal append/skip, restricted dynamic value and trusted identity mapping |
| set-variable | Request-scoped scalar variables from literals or restricted expressions |
| choose | Ordered first-match when branches with optional otherwise and nested policies |
| set-body | Literal or restricted expression replacing the request or buffered response body |
| set-status | Literal response status; reason is accepted but not transported |
| send-request | Explicit allowlisted secondary HTTP request; typed response variable, timeout and ignore-error |
| send-one-way-request | Bounded asynchronous HTTP request queue with delivery metrics |
| authentication-managed-identity | Explicitly configured local signed development token for an allowed audience |
| set-backend-service | Legacy static base-url, or allowlisted named backend selection in inbound/backend |
| forward-request | Terminal backend step supporting static timeout, fail-on-error-status-code and response buffering preference |
| include-fragment | Startup expansion of registered local XML fragments |
| validate-content | Bounded local JSON validation |
| rewrite-uri | Literal path with optional query retention, no templates |
| return-response | Early response with optional literal status, headers and expression/literal body |
| validate-jwt | Signed JWT, explicit trusted signing keys, issuer, audience, lifetime, required claims and validated token variable |
| rate-limit-by-key | Local sliding-window throttling, keyed counters, HTTP 429 and Retry-After |

Unsupported elements, attributes, expressions and protected header rewrites fail
configuration rather than being ignored. The simulator does not implement the
full APIM policy engine, unrestricted C# execution, subscription management,
or actual cloud identities.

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

## JSON content validation

Register a local, read-only JSON Schema file in the AppHost:

```csharp
apim.WithPolicySchema("synthetic-content", "synthetic-content.schema.json")
    .WithDefaultPolicySchema("synthetic-content");
```

Use the schema identifier explicitly, or omit it to use the configured default:

```xml
<validate-content unspecified-content-type-action="prevent" max-size="1024"
                  size-exceeded-action="prevent" errors-variable-name="syntheticValidation">
  <content type="application/json" validate-as="json"
           schema-id="synthetic-content" action="prevent" />
</validate-content>
```

The simulator supports JSON validation in inbound, outbound and on-error.
Rules match the media type case insensitively without parameters. The optional
content-type-map supports static from/to, missing-content-type-value and
any-content-type-value mappings to declared rules. Explicit content rules
require a JSON media type; the default schema is an explicit simulator
configuration, not an imported API definition. Supported actions are ignore
(skip), detect (record and continue), and prevent (record and stop).
Prevention returns 400 for inbound or 502 for response validation, discards
an invalid response, and executes on-error once. Validation reads the actual
buffered body length, in addition to Content-Length; it does not consume the
forwarding stream. The hard 1 MiB simulator capture limit applies independently
of these actions.

The schemas use JsonSchema.Net, compiled at startup. Draft 7, 2019-09 and
2020-12 are supported with document-local, nonrecursive JSON Pointer references.
Use schema-ref="#/components/schemas/SyntheticContent" to select a subschema
in a registered JSON document. An unknown schema, missing reference, remote
or recursive reference, unsupported dynamic reference or nested schema
resource identifier fails startup. Files are limited to 128 KiB and reference
expansion is bounded. The optional allow-additional-properties attribute
overrides object-schema additionalProperties; property names remain case
sensitive. JSON values are checked without coercion; duplicate property names
and malformed JSON are rejected. Only UTF-8 identity-encoded bodies are
validated; compressed bodies, XML/SOAP, case-insensitive property-name matching,
expression-driven content type mappings/actions and API-import schema discovery
are outside this subset. This uses the validator's dialect-default format
behavior, not a guarantee of APIM format parity.

The errors-variable-name variable is a request-local JSON array of bounded
validation rule, action and direction codes. It deliberately omits payload
values, schema names, field paths and library error text; telemetry uses the
same sanitized codes. On prevention, LastError identifies validate-content and
the reason. No schema is downloaded or exposed in the error response.

See [Azure APIM validate-content](https://learn.microsoft.com/azure/api-management/validate-content-policy)
for the broader service behavior.

## Request-scoped context and expressions

The compiler uses Roslyn **only to parse** an allowlisted expression subset.
It does not compile source, load arbitrary types, use reflection, run scripts,
execute loops or invoke arbitrary code. It recognizes scalar expressions,
casts, comparisons, short-circuit conditions, string methods, null propagation,
interpolation, simple local declarations/assignments/if/return blocks, JSON
object extraction/construction using APIM-shaped JObject/JProperty syntax,
and validated JWT claim access. Unknown names, syntax and unsupported members
are rejected where statically detectable; incompatible runtime types fail closed.
Policy authors remain trusted: authorized policies can access configured values
and explicitly select fields to be forwarded or logged.

Variables are isolated per request, including typed secondary responses and
validated JWTs that cannot be replaced with scalar values. Request and response
views expose headers, URL/query, matched route values, method, IP, bodies,
status, request ID, elapsed time and sanitized last error information. API,
operation, product and subscription IDs are supplied as static test metadata, except that
a matched operation supplies its own ID and route parameters. This is not a subscription registry.

Use `preserveContent: true` for As<string> and As<JObject> reads. Request capture
is lazy: only a reached body-dependent expression, copy-mode request or content
validation reads the body. Earlier rejections and unselected branches do not
read it. Possible post-forward body access uses a bounded capture stream;
an overflow is reported only if the captured body is actually requested.
Header/status-only outbound policies run before YARP streams the backend body, suppressing the body for 204 or 304. Body-dependent or body-mutating outbound policies and explicitly buffered forwards use the bounded response buffer. Error handling buffers only rejected responses; a transport failure after response start aborts the connection. Body capture and
secondary response bodies are limited to 1 MiB. Streaming responses, upgrades,
trailers, compressed-body decoding and arbitrary JSON/JObject methods are not
a supported conformance surface. Inbound-only policies without body access
retain the original streaming forwarding path.

## Operation-scoped policies

```csharp
apim.WithOperationPolicy("synthetic-update", "PUT",
    "/api/synthetic/{reference}", "synthetic-operation.xml");
```

WithOperationPolicy selects the operation by its original HTTP method and path,
before any rewrite. Literal segments outrank parameters; ambiguous routes fail
startup. When operations are registered, unmatched requests return 404 without
executing ingress policies or forwarding. Without registrations, the original
global-policy behavior remains. Templates support literal segments and
single-segment named parameters, not wildcards or optional parameters.
The matched values are available through context.Request.MatchedParameters,
and context.Operation.Id reflects the selected operation.

A missing operation section inherits the global section; explicit inbound and
backend sections must begin with base when the parent contains policies. Outbound
and on-error can explicitly position base or omit it. Inherited policies reuse
their compiled instances, including rate-limit state. This deliberately
restricted inheritance protects common ingress controls. The legacy static base-url is global; named backends can be selected in API configuration or by policy.

A policy rejection (including JWT, required-header, quota and content checks)
runs on-error once with sanitized LastError. A deliberate return-response
short-circuits normally and replaces existing response headers and body; protected
identity-header restrictions still apply. An unsuccessful error handler preserves
the original rejection and its authentication/rate-limit headers.

Schema pointers are evaluated within the registered document resource; selecting
or traversing an embedded schema resource with its own identifier or dialect is
rejected rather than incorrectly resolving relative references.

## API, product and fragment composition

```csharp
apim.WithNamedBackend("synthetic-secondary", secondary.GetEndpoint("https"))
    .WithPolicyFragment("synthetic-fragment", "synthetic-fragment.xml")
    .WithProductPolicy("synthetic-product", "synthetic-product.xml")
    .WithApiPolicy("synthetic-api", "/api/synthetic", "synthetic-api.xml",
        backendId: "synthetic-secondary", productId: "synthetic-product")
    .WithApiOperationPolicy("synthetic-api", "synthetic-read", "GET",
        "/api/synthetic/{reference}");
```

The existing WithBackend default remains required. Named destinations are explicitly
registered and use the same validated TLS settings as the default. A literal or
restricted expression backend-id is resolved only against this registry, never
against a caller-supplied URL. The optional API backend is the request default;
an executed named backend policy overrides it.

API registrations require explicit method/path operations within their prefix.
Operation IDs are unique across the simulator. The effective hierarchy is global,
optional product, API, operation. A product is explicitly attached to an API as
synthetic configuration, not inferred from a header or subscription key.
Existing single-global-policy/operation configurations remain valid without an API
registry. Missing child sections inherit; explicit inbound/backend sections must
start with base when a parent is nonempty. Outbound/on-error can position or omit
base. Shared parent policy instances retain their state.

Fragments have a fragment XML root and are inserted using include-fragment with
a literal fragment-id. Unknown/cyclic references, excessive expansion, scope
sections and base inside fragments fail startup. Effective policy names, scopes
and identifiers are logged at startup without expression values or payloads.
A leaf policy can declare a bounded id; LastError exposes Scope, Path and PolicyId
along with the existing sanitized error metadata.

```xml
<backend>
  <base />
  <forward-request id="synthetic-forward" timeout="10"
                   fail-on-error-status-code="true" buffer-response="false" />
</backend>
```

The terminal backend forward step selects timeout and error handling; implicit
forwarding remains the compatibility default when absent. Timeout is a YARP
activity timeout, not exact Azure response-header timeout parity. Backend status
failures retain the status and execute on-error once. Explicit buffer-response=true
forces bounded buffering; false allows streaming where safe, but body-reading
or mutating outbound policies still buffer. Inheritance cannot append backend
steps after a terminal forward. Request replay, retry, backend pools and
per-backend TLS settings are deferred. The simulator preserves the original
matched public path for context and uses the rewritten path for forwarding.
No Azure product/subscription management or live control plane is introduced.

## Synthetic secondary requests

Configure allowed origins/path prefixes and named values explicitly in an AppHost:

```csharp
apim.WithNamedValue("SyntheticLoggingEnabled", "false")
    .WithPolicyEndpoint("SyntheticFixtureUrl", fixtures.GetEndpoint("https"))
    .WithPolicyRequestTrust("certs/server-ca.pem")
    .WithPolicyRequestClientCertificate("certs/policy-peer.pem", "certs/policy-peer.key")
    .WithPolicyMetadata("synthetic-api", "synthetic-operation",
        "synthetic-product", "synthetic-subscription");
```

WithNamedValue is for nonsecret strings. WithSecretNamedValueFile mounts a private,
read-only file; its content does not enter the environment or custom telemetry.
Named references are substituted as data, including inside expression string
tokens and interpolated text; they are not re-parsed as executable source.

```xml
<send-request mode="new" response-variable-name="syntheticResponse" timeout="5" ignore-error="true">
  <set-url>{{SyntheticFixtureUrl}}/synthetic/token</set-url>
  <set-method>POST</set-method>
  <set-header name="Content-Type" exists-action="override">
    <value>application/json</value>
  </set-header>
  <set-body>{"clientCode":"synthetic-client"}</set-body>
</send-request>
```

Only explicit destinations are allowed. The secondary HTTP handler disables
redirects, cookies and proxies, uses independent TLS settings, and requires
HTTPS unless WithInsecurePolicyHttp is explicitly enabled. New mode never
implicitly forwards incoming credentials or the forwarding client's certificate.
Copy mode intentionally copies only Accept, Accept-Language, Content-Type and
(inbound/backend only) body; it is not full APIM header-copy parity.
HTTP errors are returned as response objects; timeout/transport errors yield
null with ignore-error=true, but unsafe destinations and expression errors
are never suppressed. Caller cancellation is not treated as an ignored error.

One-way requests snapshot the outgoing message into a 64-entry queue and are
sent by a single lifecycle-owned worker. Full queues reject rather than grow
without bounds. Worker results are counted without logging body, URI, headers
or credentials. Delivery is best effort; tests should wait for a collector's
assertion surface rather than assume synchronous delivery. Shutdown drains for
at most five seconds.

### Simulated managed identity

```csharp
apim.WithSimulatedManagedIdentity("certs/synthetic-identity.key",
    "synthetic-identity-issuer", "synthetic-gateway",
    "urn:synthetic:collector");
```

```xml
<authentication-managed-identity resource="urn:synthetic:collector" />
```

Only explicitly allowed audiences receive short-lived HS256 tokens from the
mounted development-only key; use a different key from external JWT and
token-exchange signing keys. No Azure resource or Entra ID token is requested.
The default token is attached as a Bearer authorization header; an explicit
output-token-variable-name captures it instead. User-assigned client IDs,
Azure token caching, Azure-managed identity credentials and actual cloud
authorization are not simulated.

The playground demonstrates this entire lifecycle using fictional token and
logging endpoints. Payload capture must be opt-in and limited to synthetic
test data; do not copy production policies, credentials or sensitive payloads
into the public example.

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
