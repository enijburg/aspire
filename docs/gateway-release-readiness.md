# Gateway simulator release readiness

The first distribution candidate is version **0.1.0**, with matching hosting
packages and local container tags, targeting .NET 10 and Aspire 17.0.2.
This is a local development/test distribution, not a production gateway or
a published Azure service replacement. The version is defined once by
`GatewaySimulatorVersion` in Directory.Build.props; do not make a breaking
release by retagging an existing published artifact.

## Functional boundary review

| Area | Application Gateway | API Management |
| --- | --- | --- |
| Routing and configuration | Named listeners, pools, settings, priorities, path rules, redirects, rewrite rules | Global/API/product/operation policy composition, named backends, static route prefix |
| TLS and trust | Modern frontend policies, SNI/profile routing, strict/passthrough mTLS, explicit backend trust and simulator-only peer mTLS | Dedicated HTTPS and isolated health plane, pinned synthetic peer and optional backend mTLS |
| Availability and state | Active health probes, affinity, bounded draining, local membership | Local exact rate limiting, bounded secondary HTTP queue and policy bodies |
| Security and policy | Bounded custom WAF rules/inspection, synthetic identity rewriting | JWT signing keys/issuer/audience/claims, content validation, restricted expressions and explicit secondary endpoints |
| Explicitly outside scope | Managed WAF rule engine, cloud networking/control plane, distributed counters, live revocation infrastructure, production availability | Full APIM/C# expression language, cloud identities, subscriptions/products control plane, distributed quota/cache, external discovery and production availability |

Both integrations intentionally implement supported local data-plane contracts,
not complete Azure services. Do not add a blanket compatibility claim to
package documentation. Retain the VSA runtime boundaries and synthetic-only
test data. Further functionality should be driven by a concrete synthetic
scenario, not by enumerating every Azure feature.

## Required verification

| Gate | Automated or manual | Evidence |
| --- | --- | --- |
| Linux restore/build and complete suite | CI | Validate workflow, including end-to-end Aspire/Docker tests |
| Native Windows restore/build and non-container gateway tests | CI | Windows job; excludes the containerized GatewayChainTests class |
| Synthetic image fidelity | CI | Both checked-in manifests must pass against the actual tagged local images |
| Package consistency and independent consumer | CI | Both exact nupkg files, included README/XML docs, consumer compilation, image version/revision labels and SHA-256 manifest |
| Windows Docker Desktop interactive AppHost | Manual | Run the playground in Windows with Linux containers; start tests resource, record results and revision |
| Isolated live Azure baseline | Manual | Optional live comparison for each service, with exact deployed configuration and report |

The automated gate runs on pull requests, main pushes and manual dispatch.
The Windows job does not claim Linux-container or dashboard execution on a
Windows host. The live Azure comparison is a separate, opt-in qualification:
CI never provisions or contacts Azure and never consumes production credentials.

## Reproduce and inspect artifacts

Run scripts/Validate-GatewayPackages.sh with an empty output directory on Linux
or WSL with a Linux container runtime, .NET SDK, Python, OpenSSL and curl:

```bash
bash scripts/Validate-GatewayPackages.sh /tmp/synthetic-gateway-release
```

A successful run produces packages/, reports/ and release-manifest.json. The
manifest records the actual checkout revision, Aspire and package versions,
package SHA-256, local image IDs, contract case counts and report SHA-256. It
explicitly records that Azure has not been qualified. In CI, download the
gateway-release-evidence artifact from the successful workflow run. Rebuild
the matching local images from the recorded revision; images are not published
to a registry. Do not treat the local image ID as a registry digest.

Before a stable release, validate the exact merged commit and record the
manual qualification outcomes (or explicitly accept their omission). Decide
whether distribution remains local or uses a registry, review the package/API
contract and version, then authorize the release/tag and any publishing
separately. This workflow does not automatically publish any package, image
or GitHub release.
