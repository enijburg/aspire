# Aspire.Hosting.ApplicationGatewaySimulator

A standalone, development-only HTTP(S) reverse proxy built with Kestrel and YARP.
Use the C# Aspire 17 hosting extension from an AppHost targeting .NET 10.

## Configuration

Every gateway uses a named topology: HTTP(S) listeners, backend pools, backend
settings and prioritized routing rules. A basic single-backend configuration
uses the same model:

```csharp
using Aspire.Hosting.ApplicationGatewaySimulator;

var gateway = builder.AddApplicationGatewaySimulator(
        "appgw", dockerBuildContext: repositoryRoot)
    .WithListener("ingress", "certs/server.pem", "certs/server.key",
        authentication: "Strict")
    .WithListenerTrust("ingress", "certs/client-ca.pem")
    .WithSyntheticKeyHeader()
    .WithBackendDestination("backend", "primary", backend.GetEndpoint("https"))
    .WithBackendSettings("https", hostSelection: "BackendAddress", probe: "ready")
    .WithBackendSettingsTrust("https", "certs/backend-ca.pem")
    .WithHealthProbe("ready", "/health/ready", host: "backend.dev.internal")
    .WithRoutingRule("backend", "ingress", 100, "backend", "https")
    .WithExternalHttpsEndpoint()
    .WaitFor(backend);
```

All certificate and key arguments are paths relative to the AppHost directory
(or absolute paths); files are mounted individually and read-only. Configure
the certificate and key explicitly. No certificate bypass is used on either hop.
When using an Aspire container endpoint as the backend, its server certificate
must match the selected TLS SNI (by default derived from the backend HTTP Host);
for example, `backend.dev.internal`. The same requirement applies to the
gateway certificate when another container uses the gateway's HTTPS endpoint.
HTTPS is required by default; plaintext backends require
`WithBackendSettings(..., allowHttp: true)` and cannot use backend TLS options.

The optional synthetic identity is read from exactly one X.500 subject serialNumber
attribute. It is an arbitrary test identifier consisting of ASCII letters, digits,
dash, underscore or period, up to 128 characters. Enabling the header requires
strict client mTLS on every forwarding listener. Caller-supplied values of the configured
header are removed and replaced with the trusted identity. Invalid, missing or
ambiguous identities are denied. Inbound certificates are validated against the
specified CA, with client-authentication EKU required.

The separate HTTP health listener serves only GET /health and cannot reach the
data plane. The HTTPS listener is proxyless to preserve TLS termination in Kestrel.
Only the HTTPS data plane is marked external by `WithExternalHttpsEndpoint`.
Aspire endpoint visibility is not a security boundary.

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
feature; without a build context the integration uses the locally tagged image. Rebuild
the local image after updating the package or changing the topology model.

## Azure v2 behavior

Azure Application Gateway does **not** present a client certificate to its
backend. Outgoing TLS authenticates the backend server by default.
For isolated synthetic chains that deliberately require peer authentication,
`WithSimulatorBackendClientCertificate("https", "certs/peer.pem", "certs/peer.key")`
is an explicit development-only extension of one backend settings object;
it is not Azure-compatible behavior and must not be used to qualify Azure
conformance. There is no separate runtime or compatibility mode.

A named topology maps to Azure concepts without introducing APIM-specific
policy execution. For example (all names are synthetic):

```csharp
var gateway = builder.AddApplicationGatewaySimulator("gateway", dockerBuildContext: repositoryRoot)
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
Configure named frontend TLS policies (TLS 1.2+ or TLS 1.3 only). Strict mode requires the configured client CA,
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
`Redirects`, `ErrorPages`, `MembershipFile`, `AccessLogsEnabled`, and `RewriteRuleFiles`. Absolute certificate paths refer to the container;
use the mounting extensions for local certificate/key files and endpoint
references for dynamic Aspire addresses. The topology is bound from `Gateway:ApplicationGateway`; the former root-level listener/backend settings are rejected.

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

The gateway creates Azure-style forwarding headers (including original
URL/host, client address/port and gateway trace ID) and correlates the trace
ID with OpenTelemetry. It replaces caller-supplied forwarding metadata
rather than trusting a forwarded chain; the port is the actual local
listener port, which may differ from Aspire's published host port.

### Affinity, draining, redirects and diagnostic behavior

Configure cookie affinity and draining per backend settings:
`WithBackendSettings("standard", cookieBasedAffinity: true, connectionDrainingSeconds: 30)`.
The default affinity cookie is `ApplicationGatewayAffinity`; the HTTPS
cross-site companion is `ApplicationGatewayAffinityCORS` (Secure, SameSite=None).
The normal cookie name can be changed with `affinityCookieName`. Tokens are
opaque simulator-local values scoped to a pool and settings object, not
Azure's wire format or authorization credentials. Unhealthy or expired
members cannot receive sticky requests.

For deterministic local deregistration tests, mount a dedicated directory
containing an initial `members.json` using
`WithBackendMembershipDirectory("synthetic-membership")`. This read-only
mount is polled every 250 ms. Its JSON maps pool names to lists of
deregistered members, for example:

```json
{"primary":["instance-a"]}
```

Atomically replace the file to deregister members; replace it with `{}`
to register all configured members. Invalid updates leave the last valid
snapshot in effect. New non-affinity requests exclude deregistered members.
Existing requests and valid affinity-bound clients continue until the drain
deadline, at which point active forwarding is cancelled and new requests
fail over. The duration is 1–3600 seconds (30 seconds by default, including
when set to zero). Active probe failures are independent of deregistration.
Re-registration starts a new lease generation; an old drain deadline is
not extended. This is a local test mechanism, not the Azure control plane.

HTTP-to-HTTPS redirects use a distinct listener port and an explicit
redirect target. For example, alongside the named secure listener above:

```csharp
gateway.WithHttpListener("redirect-http", 8081, ["api.synthetic.test"])
    .WithGatewayListenerEndpoint("redirect-http", 8081, protocol: "http")
    .WithRedirect("secure-redirect", 301, targetListener: "secure",
        targetPort: 8443)
    .WithRoutingRule("redirect-rule", "redirect-http", 5, redirect: "secure-redirect");
```

Use `targetUrl` instead for a fixed external HTTP(S) URL. Rules and path
rules can redirect with 301, 302, 303 or 307, preserving or suppressing the
path/query independently. Fixed external URL query parameters are retained.
Listener redirects use the configured target listener port unless an explicit
advertised port is provided; this may differ from Aspire's published port.
Unknown targets, conflicting actions and listener redirect cycles are rejected.

Configure `WithCustomErrorPage(502, "synthetic-error.html")` globally
or pass a listener name to apply listener-specific pages. Supported status
codes: 400, 403, 405, 408, 500, 502, 503 and 504. HTML is loaded once from a
read-only local UTF-8 file (1 MiB maximum); listener configuration replaces
the global map. Only gateway-generated HTTP errors are replaced, never
backend error responses or TLS handshake failures. Errors after response
start close the connection rather than replacing an already-started response.

Structured access records are enabled by default and can be disabled via
`WithAccessLogs(false)`. They include transaction ID, listener, rule,
backend pool/settings/member, original host/path, method, protocol, status,
backend status, elapsed time, TLS protocol and certificate verification
result. They omit raw query values, headers, cookies, bodies and certificate
contents. The trace ID and routing/error metadata are correlated with OTEL
spans. Health-plane requests are excluded.

Enable HTTP/2 on all HTTPS listeners sharing a port with `enableHttp2: true`;
the simulator uses HTTP/1.1 to backends. HTTP/1.1 WebSocket upgrades are
forwarded bidirectionally with the backend settings timeout as the inactivity
timeout. Revocation can be exercised deterministically using
`WithRevokedClientCertificates("secure", syntheticSha256Fingerprint)` on a
strict listener. This uses certificate SHA-256 fingerprints, not network
OCSP/CRL lookups.

### Frontend TLS policy qualification

The default named-topology TLS policy is `AppGwSslPolicy20220101`.
Register modern predefined policies and CustomV2 policies, then attach
them globally or to individual HTTPS listeners:

```csharp
gateway.WithTlsPolicy("modern", "AppGwSslPolicy20220101S")
    .WithGlobalTlsPolicy("modern")
    .WithCustomTlsPolicy("restricted", "1.2",
        "TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256")
    .WithCustomTlsPolicy("tls13", "1.3");
```

Pass `tlsPolicy: "restricted"` to `WithListener` to override the global
selection for that SNI listener. Configuration JSON uses `TlsPolicies`
and `TlsPolicy`. The former listener-level minimum-version scalar has
been removed; there is one named-policy runtime. The two 2022
predefined policies enforce their documented cipher membership, with
the S policy excluding CBC suites. The CustomV2 simulator subset accepts
the modern ECDHE AES-GCM/CBC SHA-2 suites from the 2022 policy; the two
TLS 1.3 AES-GCM suites are always included. A TLS 1.3-only policy takes
no custom cipher list. Obsolete TLS versions and unknown or conflicting
configuration fail at startup. The Linux container negotiates using
OpenSSL and .NET's actual cipher allowlist; exact Azure cipher priority,
platform-supported certificate combinations, and FIPS certification are
not claimed. TLS session resumption is disabled on ingress. Outgoing
Application Gateway TLS supports 1.2/1.3 and is not configurable through
frontend policies. The access log and OTEL span record the negotiated
TLS version and cipher suite.

### Custom WAF policies (development-only subset)

Mount a named policy with `WithWafPolicy("synthetic", "synthetic-waf.json")`.
Use `WithGlobalWafPolicy("synthetic")` for the whole gateway, or pass
`wafPolicy: "synthetic"` to `WithListener`, `WithHttpListener` or
`WithPathRule`. The most specific attachment replaces (does not merge)
the inherited policy. Each listener and explicitly associated path maintains
its own counters, even if they reuse the same policy definition.

```json
{
  "mode": "Prevention",
  "customRules": [
    {
      "name": "synthetic-block",
      "priority": 10,
      "ruleType": "MatchRule",
      "action": "Block",
      "matchConditions": [
        {
          "matchVariables": [
            {"variableName": "RequestHeaders", "selector": "X-Synthetic-Mode"}
          ],
          "operator": "Equal",
          "matchValues": ["synthetic-block"],
          "transforms": ["Lowercase"]
        }
      ]
    }
  ]
}
```

Rules evaluate in ascending unique priority (1–100). Conditions combine
with AND; match variables and values combine with OR. Negation applies
per variable. `Allow` and `Block` stop further custom evaluation;
`Log` continues. Prevention blocks with gateway-generated 403;
Detection records matches without blocking. Disabled policies or rules do
not evaluate. A WAF Allow never bypasses listener authentication.
Header-only rewrites evaluate WAF before changing headers; URL/query
rewrite sets evaluate afterwards using the effective routing target.

Supported variables: RemoteAddr (actual socket), RequestMethod, RequestUri,
QueryString, RequestHeaders and RequestCookies (selected by name), plus
RequestBody and PostArgs for the bounded content types described below.
Supported operators: Equal, Any, Contains, BeginsWith, EndsWith, Regex and
IPMatch (IPv4/IPv6 address or CIDR). Regex is a bounded non-backtracking
.NET subset. Transforms: Lowercase, Uppercase, Trim, UrlDecode, UrlEncode,
RemoveNulls and HtmlEntityDecode. Comparisons are ordinal and case-sensitive
unless transformed. Unknown settings and invalid references fail at startup.

RateLimitRule uses `rateLimitThreshold` (1–1000),
`rateLimitDurationMinutes` (1 or 5) and `groupBy` (ClientAddr or None);
actions Block and Log are supported. A bounded, process-local sliding
window admits up to the threshold, then matches subsequent requests until
accepted timestamps expire. At most 10 rate rules per policy and 256
groups per rule/attachment are supported; untracked groups at capacity
match until existing groups expire. This is intentionally deterministic,
not Azure's distributed or approximate throttling algorithm.
Structured ApplicationGatewayFirewallLog records contain transaction ID,
listener, policy, rule, priority and result, without matched values.
WAF metadata is correlated with the gateway OTEL trace.

#### Request-body inspection

Settings in a WAF JSON policy are independent:

- `requestBodyCheck` (default true): enables custom body matching.
- `requestBodyEnforcement` (default true): enables the request size limit.
- `maxRequestBodySizeInKb` (default 128): prevention returns 413 above this size.
- `requestBodyInspectionLimitInKb` (default 128): maximum inspected prefix.

Both limits accept 1–1024 KiB in the simulator, including small synthetic
test limits; these are not Azure deployment quota values. High-priority
terminal header/URI rules execute before body reads and size enforcement.
Detection reports size violations and forwards the original content.
Chunked bodies are handled by replaying the bounded byte prefix followed
by the original stream; forwarded content is never truncated.

`RequestBody` inspects raw UTF-8 URL-encoded form and XML/SOAP text only.
`PostArgs` accepts selected decoded form fields and top-level JSON scalar
properties (including duplicates). Incomplete form fields or truncated
JSON documents are not parsed. Unsupported media types, non-UTF-8 and
compressed bodies are not inspected, but size enforcement remains
independent. Multipart uploads are not interpreted and use the ordinary
size limit; file-specific enforcement is not implemented. No body values
are included in diagnostic records.

The custom WAF subset is a functional integration-test simulator, **not a
security product**. No managed DRS/CRS signatures, multipart inspection,
geo rules, managed exclusions, JavaScript challenges, CAPTCHA, XFF-based
rate grouping, or real cloud WAF protection are implemented. Unsupported
configuration is rejected rather than silently simulated.

### Deliberate limits

This is not a full Azure implementation. Strict certificate checks use the
existing explicit development CA trust path; online OCSP is not simulated.
Outgoing peer mTLS is available only through the explicit simulator extension.
The gateway supports HTTP and HTTPS data listeners (HTTP backend is opt-in).
Wildcard host matching is limited to leading `*.`; probe body scanning is
bounded to 64 KiB of text. Azure exact PEM formatting, all RE2 constructs,
multi-instance probe timing, JA4, managed WAF and infrastructure behavior are not
claimed. Verify deployment-specific TLS/status behavior on the actual
gateway. See the [synthetic conformance harness](../../scripts/conformance/README.md)
for optional Azure comparison and the [playground](../../playground/GatewaySimulation/README.md).
