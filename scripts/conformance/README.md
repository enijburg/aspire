# Synthetic Azure Application Gateway comparison

The checked-in case manifest is a **small supported-contract suite**, not
an exhaustive certification of Azure Application Gateway or WAF. CI exercises
the comparison runner against an ephemeral local HTTPS fixture and runs the
full simulator integration suite. No live Azure deployment is created or
contacted automatically.

## Optional live comparison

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
python3 scripts/conformance/compare_application_gateway.py \
  --simulator-url https://strict.synthetic.test:8443 \
  --azure-url https://synthetic-azure.example.test \
  --simulator-ca /path/to/synthetic-server-ca.pem \
  --azure-ca /path/to/synthetic-azure-server-ca.pem \
  --client-cert /path/to/synthetic-client.pem \
  --client-key /path/to/synthetic-client.key
```

The example hostnames are placeholders, not actual Azure resources.
The script makes only the checked-in synthetic requests, never follows
redirects, verifies hostname/certificate trust, and compares each response
to its explicit expected status, TLS version and (when specified) exact
body. Reports contain case names, statuses, TLS versions and match flags,
never raw response bodies, headers or keys. Transport errors and unexpected
results return nonzero. HTTP/2, live Azure cipher priority, managed WAF,
distributed throttling and cloud infrastructure behavior remain outside
this runner. Retain the report for the exact deployed configuration and
code revision before describing a live Azure result as qualified.

References:
- https://learn.microsoft.com/azure/application-gateway/application-gateway-ssl-policy-overview
- https://learn.microsoft.com/azure/web-application-firewall/ag/custom-waf-rules-overview
- https://learn.microsoft.com/azure/web-application-firewall/ag/application-gateway-waf-request-size-limits
- https://learn.microsoft.com/azure/application-gateway/http-response-codes
