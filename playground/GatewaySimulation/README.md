# GatewaySimulation

A standalone Aspire 17 / .NET 10 playground for the two gateway simulators.

```mermaid
flowchart LR
    Client["MSTest client"] -->|mTLS| AG["Application Gateway simulator"]
    AG -->|Local-only peer mTLS and synthetic key| APIM["API Management simulator"]
    APIM -->|mTLS and mapped backend key| API["Backend API"]
```

The AppHost builds the simulator and synthetic fixture Linux containers locally and uses a unique, short-lived
test PKI for each execution. There are separate trust roots for servers,
external clients and service peers. Internal listeners pin the expected peer
certificate, preventing callers from bypassing the proxy chain even if they can
reach mapped ports. The first AppGW uses the same named v2 topology as the independent
Azure-compatible fixture; only the first explicitly enables the simulator-only
backend client certificate. The development containers run as root to read owner-only test key files on bind mounts.
Private keys are generated in a temporary directory, mounted
read-only and removed after normal teardown. An interrupted or forcibly killed run
may leave its temporary directory; remove it if needed. No keys are committed. A separate per-run RSA signing key generates test JWTs; only its public modulus and exponent are inserted into the mounted APIM policy.

Server certificates include the resource name, its Aspire container-network DNS
name (`<resource>.dev.internal`) and the localhost/loopback addresses used by
host-side tests. If supplying your own certificates, include the corresponding
DNS names in their subject alternative names (SANs). Keep server hostname and
custom-root validation enabled on all HTTPS hops.

## Run

Install the .NET 10 SDK, matching Aspire 17.0.2 CLI and a Linux container runtime
(Docker Desktop or Docker Engine under WSL/Linux).

From the repository root:

```powershell
dotnet dev-certs https
dotnet restore Aspire.slnx
dotnet build Aspire.slnx --no-restore
dotnet test --project playground/GatewaySimulation/GatewaySimulation.Tests/GatewaySimulation.Tests.csproj --no-build
```

The same integration tests can be run in the dashboard:

```powershell
Set-Location playground/GatewaySimulation/GatewaySimulation.AppHost
aspire run
```

Wait until the gateway and fixture resources are healthy, then explicitly start
the tests resource. Tests use independently configured named clients, with
custom CA validation and no server certificate bypass. All test identities
are artificial strings; no external credentials or Azure resources are needed.

## Expected coverage

- Valid certificate-derived synthetic identities reach the backend under its own X-Backend-Key header; the original X-Synthetic-Key remains available for diagnostics.
- Distinct client certificates keep identities separate across connection pools.
- Injected duplicate ingress identity, backend identity and policy headers are overwritten; a caller-supplied backend identity without a trusted source is rejected.
- Missing, malformed, duplicate and unauthorized synthetic keys are denied.
- Missing, expired and untrusted client certificates are rejected.
- Direct API-management/backend requests with the wrong service peer are denied.
- HTTP health ports cannot forward requests.
- Inbound policy checks, static header rewriting, request path rewriting and rejection.
- RSA JWT signature, issuer, audience, lifetime and required claim validation in APIM.
- A real HTTP 429 with Retry-After, isolated per validated JWT subject.
- Unit coverage of invalid JWTs, policy parsing, rate-limit concurrency and sliding-window expiry.
- Policy parser rejects unsupported or unsafe configurations.
- Custom chain validation requires appropriate EKU and enforces certificate hostname.

An exact HTTP status is asserted when authentication succeeded and an HTTP
response is available. The AppGW strict listener rejects missing or invalid certificates with HTTP 400 when
the TLS stack permits an HTTP response; handshake rejection is also accepted.
Direct attempts against pinned APIM/backend listeners remain TLS failures.

## Troubleshooting forwarding failures

A healthy resource only proves that its separate HTTP health listener responds.
For HTTP 502, inspect active backend probe transitions, the gateway's
`Yarp.ReverseProxy.Forwarder` logs and the resolved named backend destination
under `Gateway__ApplicationGateway__BackendPools` in the Aspire dashboard. Verify that the
backend certificate SAN matches the destination hostname and that the backend
trust root and, only for the local pinned chain, the simulator outgoing client
certificate are configured correctly. APIM readiness is probed on its HTTPS
data plane; the expected 403 for a peer without a synthetic identity denotes readiness.

## Scope

Local data-plane behavior only: no Azure control-plane provisioning, managed WAF
rule sets, full policy language, online revocation service or production network simulation.
The feature intentionally does not use App Model v2.


## Architecture and qualification

APIM compiles policy XML once into ordered vertical policy slices: each slice
owns parsing, validation and execution. Shared XML syntax, expression parsing
and policy dispatch are kept small. Each simulator owns its configuration,
startup, YARP forwarding and feature execution. The shared core contains only
cross-simulator primitives: certificate trust, TLS listener and outbound transport,
synthetic identity, health-plane isolation and telemetry. Both runtime projects
reference YARP directly; the shared core does not depend on it. Tests cover both RSA and the DevJwt factory's
HS256 tokens, rejected unmatched routes without quota consumption, and the
explicit HTTP-development opt-in. The AppHost-managed tests set the explicit
execution marker; direct tests own their AppHost. Local-only images and NuGet
packages share a version. Run the package qualification on Linux with
`bash scripts/Validate-GatewayPackages.sh /tmp/synthetic-gateway-release` from the repository root. See the [release-readiness checklist](../../docs/gateway-release-readiness.md).

Windows with Docker Desktop Linux containers: run the existing playground
instructions and start the tests resource in the Aspire dashboard for the
AppHost-mode qualification. Linux CI runs the standalone integration tests and both synthetic image contracts.
Windows CI builds the solution and runs non-container gateway tests; Windows
Docker Desktop/dashboard interactive qualification remains a separate manual check.


## Architecture review and consolidation

| Finding | Resolution |
| --- | --- |
| APIM startup and policy-specific options lived in the shared runtime. | APIM owns its runtime, configuration validation and options. Application Gateway retains its named topology and feature slices; the fixture binds listener-only settings. |
| Outbound HTTP/TLS defaults were duplicated across forwarding, probing and secondary policy calls. | The shared transport factory disables automatic redirects, proxy discovery, cookies and decompression and explicitly enables TLS 1.2/1.3. Trust and client certificates remain explicit per transport, with APIM secondary endpoints independently configured. |
| A backend error could return affinity cookies under gateway-owned names. | The affinity slice removes those names on both success and failure; it issues its own cookies only for responses below HTTP 500 and preserves unrelated application cookies. |

The hosting resources, environment configuration shape and policy XML are
unchanged. No legacy internal runtime entry point or option aliases are retained.
The regression suite verifies APIM configuration binding, shared transport
settings, affinity ownership on HTTP success and failure, and the existing
end-to-end synthetic mTLS chain. Azure-service fidelity remains bounded by the
documented supported policy/topology subsets; the synthetic conformance
comparison is not evidence of live Azure parity.

## Synthetic policy lifecycle qualification

The policy-fixtures resource hosts a fictional token exchange endpoint and an
in-memory logging collector, both accessible only through a pinned development
mTLS peer. The shared sample image is run in a separate container for the
fixtures. The backend validates the independently signed exchanged JWT; it
rejects forwarded subscription credentials. The collector validates a separate
simulated managed identity JWT. All signing keys and certificates are freshly
generated and mounted read-only for each run.

The XML uses synthetic request/metadata names and covers typed variables,
named values, multi-statement extraction, nested choose, send-request,
response JSON extraction, dynamic Authorization override, credential removal,
backend/outbound/on-error stages and asynchronous one-way logging. The pinned named gateway chain continues to exercise the original inbound policies.
Payload logging is explicitly enabled only in this synthetic fixture.


### Synthetic content validation

The `synthetic-content.schema.json` fixture is mounted read-only and registered as
`synthetic-content`. The fictional `validation` test scenario validates JSON
with required `reference` and `quantity` fields and a 1024-byte policy limit.
The backend echoes the original body for assertions; malformed/schema-invalid
or oversized bodies are rejected before forwarding. Tests also cover detect
mode, outbound rejection, safe static content-type mapping and local schema
references without network access.


### Operation-specific policy qualification

The playground registers GET and POST /api/test and PUT /api/synthetic/{reference}.
The PUT operation inherits the global identity/JWT/quota policy, validates its
own JSON body, maps the matched synthetic reference into a backend header and
rewrites to the fictional backend endpoint. Tests assert valid/invalid content,
unmatched methods, original matched parameters, and error-stage execution.
The original validation scenario remains available for compatibility.


### Composition and forwarding qualification

Synthetic API and product policies inherit the global policy, and a mounted
fragment supplies a product header. A second API selects the named fixture
backend and explicitly configures forward-request. Its header-only outbound
policy streams a response larger than the normal policy capture limit.
A separate backend error exercises scoped on-error and LastError.PolicyId.


### Application Gateway P2 qualification

The named-topology synthetic gateway also exercises HTTP-to-HTTPS and
internal/external path redirects, HTTP/2 frontend to HTTP/1.1 backend,
WebSocket echo, cookie affinity (including the CORS companion cookie),
membership-driven connection drain and failover, strict-listener synthetic
certificate revocation and global/listener custom HTTP error pages.
The backend error fixture proves that gateway-owned error pages do not
replace backend-generated responses. Unit tests cover membership validation,
drain generations, redirect components, scoped affinity tokens, revocation
configuration and structured access records without query or header values.
The membership file, certificates and all fixture payloads are synthetic;
the tests restore pool membership and health after mutation.


### Custom WAF qualification

Synthetic global, strict-listener and detection-path WAF definitions exercise
policy override, allow/block/log ordering, detection vs prevention, pre-header
and post-URL rewrite evaluation, and deterministic local rate-limit behavior.
Unit tests exercise selector transformations and negation, socket IP/CIDR,
rate expiry and cardinality bounds, attachment-isolated counters, invalid
configuration and disabled rules. No production policy or managed WAF signatures
are included.


### TLS and request-body qualification

The strict synthetic listener uses a CustomV2 policy which accepts TLS 1.2
with one selected ECDHE-RSA AES-GCM suite and TLS 1.3 with its mandatory
AES-GCM suites. The passthrough listener requires TLS 1.3. Linux CI
qualifies both successful and rejected TLS 1.2 cipher negotiations.
Synthetic body tests validate raw form rules, JSON argument rules,
prevention 413 (fixed-length and chunked), detection forwarding and
high-priority allows. Forwarded payloads are compared byte-for-byte.

The separate [conformance harness](../../scripts/conformance/README.md)
can compare the same synthetic HTTP and TLS contracts against a configured
Azure test deployment; normal CI validates the harness locally without Azure.
