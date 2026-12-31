# Synthetic gateway contract qualification

These manifests are small, explicit supported-contract suites, not exhaustive
Azure certification. All cases contain only synthetic values. CI runs both
manifests against the actual locally built simulator containers with a fresh
private test PKI and a synthetic HTTPS echo backend. The report identifies this
as **simulator-only**, not evidence of live Azure parity.

| Service | Manifest | Cases |
| --- | --- | --- |
| Application Gateway | application_gateway_synthetic.json | TLS 1.2/1.3, body preservation, header/raw body/JSON argument blocking and detection policy behavior (7) |
| API Management | api_management_synthetic.json | Required header rejection, local response, backend rewrite/echo, outbound and on-error headers (5) |

Run the complete package and image qualification from the repository root on
Linux (or WSL with Docker Linux containers), using an empty output directory:

```bash
bash scripts/Validate-GatewayPackages.sh /tmp/synthetic-gateway-release
```

This builds both package/image pairs, compiles an independent package consumer,
starts the actual local images, and retains only package files, sanitized
contract reports and a revision/version/SHA-256 manifest. Ephemeral certificates,
private keys and containers are cleaned up. No live Azure resource is created.

## Optional live comparison: Application Gateway

1. Configure an isolated Azure Application Gateway v2 test instance with a
   modern TLS 1.2/1.3 policy, synthetic server and client CA trust, a synthetic
   echo backend for POST /synthetic-body and GET /ready (200), and WAF rules
   equivalent to the playground strict and detection policies. Keep the
   request paths and synthetic marker values from the manifest. The
   detection path must return 200. Configure the relevant Azure managed
   rule set separately; managed rule effects are outside simulator scope.
2. Start the repository's synthetic GatewaySimulation AppHost. Use the
   strict listener's published HTTPS port. Ensure both endpoint names
   resolve to their respective gateway addresses and match their server
   certificates (a local hosts entry can be used for strict.synthetic.test).
3. Use a generated synthetic mTLS certificate and key trusted by both
   listeners. Never use production endpoints, credentials or payloads.
   Pass separate CA PEM files if using private server CAs; certificate
   validation is never disabled.

```bash
python3 scripts/conformance/compare_gateways.py \
  --service application-gateway \
  --simulator-url https://strict.synthetic.test:8443 \
  --azure-url https://synthetic-azure.example.test \
  --simulator-ca /path/to/synthetic-server-ca.pem \
  --azure-ca /path/to/synthetic-azure-server-ca.pem \
  --client-cert /path/to/synthetic-client.pem \
  --client-key /path/to/synthetic-client.key
```

## Optional live comparison: API Management

1. Deploy an isolated test API with URL suffix `contract`, GET `/ready`
   and POST `/echo`, subscription requirement disabled for this synthetic API,
   and a synthetic HTTPS backend that echoes POST `/synthetic-body` exactly.
2. Apply [synthetic-apim-policy.xml](synthetic-apim-policy.xml) at that API scope.
   Configure the simulator with the same policy file, `Gateway__RoutePrefix=/contract`,
   the trusted echo backend and server certificate. Do not use the playground's
   unrelated pinned-peer/JWT policy for this contract.
3. Ensure both HTTPS origins match their server certificates. Use private CA
   files where necessary. This contract does not require client certificates;
   if both test endpoints enforce mTLS, supply the synthetic certificate pair.

```bash
python3 scripts/conformance/compare_gateways.py \
  --service api-management \
  --simulator-url https://localhost:8443 \
  --azure-url https://synthetic-apim.example.test \
  --simulator-ca /path/to/synthetic-server-ca.pem
```

Omit `--azure-url` for simulator-only execution. The example hostnames are
placeholders, not actual Azure resources. The runner makes only checked-in
synthetic requests, never follows redirects, verifies hostname/certificate
trust, and checks each response against explicit status, body, selected headers
and TLS expectations. Reports contain case names, statuses, TLS versions and
match flags, never raw response bodies, headers, origins or keys.
Transport errors and unexpected results return nonzero.

Retain a live comparison report together with the exact deployed configuration
and code revision before claiming live qualification. HTTP/2/cipher preference,
managed WAF, distributed throttling, complete APIM expression semantics and
cloud control-plane behavior remain outside these manifests.

References:
- https://learn.microsoft.com/azure/application-gateway/application-gateway-ssl-policy-overview
- https://learn.microsoft.com/azure/web-application-firewall/ag/custom-waf-rules-overview
- https://learn.microsoft.com/azure/web-application-firewall/ag/application-gateway-waf-request-size-limits
- https://learn.microsoft.com/azure/api-management/check-header-policy
- https://learn.microsoft.com/azure/api-management/return-response-policy
- https://learn.microsoft.com/azure/api-management/rewrite-uri-policy
