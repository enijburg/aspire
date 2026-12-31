using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.ApplicationGatewaySimulator;
using Aspire.Hosting.ApiManagementSimulator;
using GatewaySimulation.AppHost;

var builder = DistributedApplication.CreateBuilder(args);
var suppliedDirectory = builder.Configuration["GatewaySimulation:CertificateDirectory"];
using var generated = suppliedDirectory is null ? TestCertificates.Create() : null;
var certificates = suppliedDirectory ?? generated!.RootDirectory;
var root = Path.GetFullPath("../../..", builder.AppHostDirectory);
string Cert(string name) => Path.Combine(certificates, name + ".pem");
string Key(string name) => Path.Combine(certificates, name + ".key");
var policyPath = Path.Combine(certificates, "gateway-policies.xml");
var policyTemplate = File.ReadAllText(Path.Combine(builder.AppHostDirectory, "policies.xml"));
File.WriteAllText(policyPath, policyTemplate
    .Replace("__JWT_RSA_MODULUS__", File.ReadAllText(Path.Combine(certificates, "jwt-signing.n")), StringComparison.Ordinal)
    .Replace("__JWT_RSA_EXPONENT__", File.ReadAllText(Path.Combine(certificates, "jwt-signing.e")), StringComparison.Ordinal));

var backend = builder.AddDockerfile("backend", root,
        "playground/GatewaySimulation/GatewaySimulation.Api/Dockerfile")
    .WithHttpsEndpoint(targetPort: 8443, name: "https", isProxied: false)
    .WithHttpEndpoint(targetPort: 8080, name: "health")
    .WithHttpHealthCheck("/health", endpointName: "health")
    .WithOtlpExporter()
    .WithBindMount(Cert("backend"), "/certificates/server.pem", isReadOnly: true)
    .WithBindMount(Key("backend"), "/certificates/server.key", isReadOnly: true)
    .WithBindMount(Cert("peer-ca"), "/certificates/client-ca.pem", isReadOnly: true)
    .WithBindMount(Cert("apim-peer"), "/certificates/trusted-client.pem", isReadOnly: true)
    .WithEnvironment("Gateway__ServerCertificate", "/certificates/server.pem")
    .WithEnvironment("Gateway__ServerKey", "/certificates/server.key")
    .WithEnvironment("Gateway__RequireClientCertificate", "true")
    .WithEnvironment("Gateway__TrustedClientCa", "/certificates/client-ca.pem")
    .WithEnvironment("Gateway__TrustedClientCertificate", "/certificates/trusted-client.pem")
    .WithBindMount(Key("synthetic-exchange"), "/certificates/exchange.key", isReadOnly: true)
    .WithEnvironment("SyntheticFixture__ExchangeKey", "/certificates/exchange.key");

var fixtures = builder.AddDockerfile("policy-fixtures", root,
        "playground/GatewaySimulation/GatewaySimulation.Api/Dockerfile")
    .WithHttpsEndpoint(targetPort: 8443, name: "https", isProxied: false)
    .WithHttpEndpoint(targetPort: 8080, name: "health")
    .WithHttpHealthCheck("/health", endpointName: "health")
    .WithOtlpExporter()
    .WithBindMount(Cert("policy-fixtures"), "/certificates/server.pem", isReadOnly: true)
    .WithBindMount(Key("policy-fixtures"), "/certificates/server.key", isReadOnly: true)
    .WithBindMount(Cert("peer-ca"), "/certificates/client-ca.pem", isReadOnly: true)
    .WithBindMount(Cert("apim-peer"), "/certificates/trusted-client.pem", isReadOnly: true)
    .WithBindMount(Key("synthetic-exchange"), "/certificates/exchange.key", isReadOnly: true)
    .WithBindMount(Key("synthetic-identity"), "/certificates/identity.key", isReadOnly: true)
    .WithEnvironment("Gateway__ServerCertificate", "/certificates/server.pem")
    .WithEnvironment("Gateway__ServerKey", "/certificates/server.key")
    .WithEnvironment("Gateway__RequireClientCertificate", "true")
    .WithEnvironment("Gateway__TrustedClientCa", "/certificates/client-ca.pem")
    .WithEnvironment("Gateway__TrustedClientCertificate", "/certificates/trusted-client.pem")
    .WithEnvironment("SyntheticFixture__Enabled", "true")
    .WithEnvironment("SyntheticFixture__ExchangeKey", "/certificates/exchange.key")
    .WithEnvironment("SyntheticFixture__IdentityKey", "/certificates/identity.key");

var apim = builder.AddApiManagementSimulator("apim", dockerBuildContext: root)
    .WithBackend(backend.GetEndpoint("https"))
    .WithServerCertificate(Cert("apim"), Key("apim"))
    .WithMutualTls()
    .WithTrustedClientCa(Cert("peer-ca"))
    .WithTrustedClientCertificate(Cert("appgw-peer"))
    .WithRequiredSyntheticKey()
    .WithAllowedSyntheticKeys("synthetic-alpha", "synthetic-beta")
    .WithBackendTrust(Cert("server-ca"))
    .WithBackendClientCertificate(Cert("apim-peer"), Key("apim-peer"))
    .WithRoutePrefix("/api")
    .WithJwtSigningKeyFile(Path.Combine(certificates, "dev-jwt-signing.key"))
    .WithPolicyEndpoint("SyntheticFixtureUrl", fixtures.GetEndpoint("https"))
    .WithNamedValue("SyntheticLoggingEnabled", "true")
    .WithPolicyMetadata("synthetic-api", "synthetic-operation", "synthetic-product", "synthetic-subscription")
    .WithPolicyRequestTrust(Cert("server-ca"))
    .WithPolicyRequestClientCertificate(Cert("apim-peer"), Key("apim-peer"))
    .WithSimulatedManagedIdentity(Key("synthetic-identity"), "synthetic-identity-issuer",
        "synthetic-gateway", "urn:synthetic:collector")
    .WithPolicySchema("synthetic-content", Path.Combine(builder.AppHostDirectory, "synthetic-content.schema.json"))
    .WithPolicyFile(policyPath)
    .WithNamedBackend("synthetic-secondary", fixtures.GetEndpoint("https"))
    .WithPolicyFragment("synthetic-fragment", Path.Combine(builder.AppHostDirectory, "synthetic-fragment.xml"))
    .WithProductPolicy("synthetic-product", Path.Combine(builder.AppHostDirectory, "synthetic-product.xml"))
    .WithApiPolicy("synthetic-api", "/api", productId: "synthetic-product")
    .WithApiPolicy("synthetic-stream-api", "/api/stream", Path.Combine(builder.AppHostDirectory, "synthetic-stream-api.xml"),
        backendId: "synthetic-secondary", productId: "synthetic-product")
    .WithApiOperationPolicy("synthetic-stream-api", "synthetic-stream", "GET", "/api/stream/large")
    .WithApiOperationPolicy("synthetic-stream-api", "synthetic-fail", "GET", "/api/stream/fail")
    .WithApiOperationPolicy("synthetic-stream-api", "synthetic-partial", "GET", "/api/stream/partial")
    .WithApiOperationPolicy("synthetic-api", "synthetic-get", "GET", "/api/test")
    .WithApiOperationPolicy("synthetic-api", "synthetic-post", "POST", "/api/test")
    .WithApiOperationPolicy("synthetic-api", "synthetic-put", "PUT", "/api/synthetic/{reference}",
        Path.Combine(builder.AppHostDirectory, "synthetic-operation.xml"))
    .WaitFor(backend)
    .WaitFor(fixtures);

var appgw = builder.AddApplicationGatewaySimulator("appgw", dockerBuildContext: root)
    .WithListener("ingress", Cert("appgw"), Key("appgw"), authentication: "Strict")
    .WithListenerTrust("ingress", Cert("client-ca"))
    .WithSyntheticKeyHeader()
    .WithBackendDestination("apim", "primary", apim.GetEndpoint("https"))
    .WithBackendSettings("apim", hostSelection: "BackendAddress", probe: "apim-ready")
    .WithBackendSettingsTrust("apim", Cert("server-ca"))
    .WithSimulatorBackendClientCertificate("apim", Cert("appgw-peer"), Key("appgw-peer"))
    // The pinned APIM accepts the authenticated gateway's TLS connection but rejects a probe
    // without the synthetic identity header. Treat that expected 403 as readiness.
    .WithHealthProbe("apim-ready", "/api/test", host: "apim.dev.internal", intervalSeconds: 1,
        timeoutSeconds: 5, unhealthyThreshold: 1, statusCodes: "403")
    .WithRoutingRule("apim-rule", "ingress", 100, "apim", "apim")
    .WithExternalHttpsEndpoint()
    .WaitFor(apim);

// Independent Azure-compatible topology without the optional simulator-only peer authentication.
var gatewayA = AddGatewayFixture("synthetic-gateway-a", "synthetic-a");
var gatewayB = AddGatewayFixture("synthetic-gateway-b", "synthetic-b");

var membershipDirectory = Path.Combine(certificates, "synthetic-membership");
Directory.CreateDirectory(membershipDirectory);
File.WriteAllText(Path.Combine(membershipDirectory, "members.json"), "{}");
using var revokedCertificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(Cert("beta"));
var revokedFingerprint = revokedCertificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);

var gatewayV2 = builder.AddApplicationGatewaySimulator("appgw-v2", dockerBuildContext: root)
    .WithListener("strict", Cert("appgw-v2"), Key("appgw-v2"), ["strict.synthetic.test"],
        authentication: "Strict", enableHttp2: true, tlsPolicy: "synthetic-custom", wafPolicy: "strict")
    .WithListenerTrust("strict", Cert("client-ca"), verifyIssuerDn: true)
    .WithRevokedClientCertificates("strict", revokedFingerprint)
    .WithListener("pass", Cert("appgw-v2"), Key("appgw-v2"), ["pass.synthetic.test", "localhost"],
        authentication: "Passthrough", enableHttp2: true, tlsPolicy: "synthetic-tls13")
    .WithTlsPolicy("synthetic-modern", "AppGwSslPolicy20220101S")
    .WithGlobalTlsPolicy("synthetic-modern")
    .WithCustomTlsPolicy("synthetic-custom", "1.2", "TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256")
    .WithCustomTlsPolicy("synthetic-tls13", "1.3")
    .WithHttpListener("redirect-http", 8081, ["strict.synthetic.test"])
    .WithGatewayListenerEndpoint("redirect-http", 8081, protocol: "http")
    .WithBackendMembershipDirectory(membershipDirectory)
    .WithBackendDestination("primary", "a", gatewayA.GetEndpoint("https"))
    .WithBackendDestination("primary", "b", gatewayB.GetEndpoint("https"))
    .WithBackendDestination("secondary", "b", gatewayB.GetEndpoint("https"))
    .WithBackendSettings("standard", timeoutSeconds: 1, sniName: "backend", probe: "ready",
        cookieBasedAffinity: true, connectionDrainingSeconds: 5)
    .WithBackendSettingsTrust("standard", Cert("server-ca"))
    .WithBackendSettings("secondary", timeoutSeconds: 1, hostSelection: "Override", hostName: "synthetic-backend.test",
        sniName: "backend", pathOverride: "/synthetic-target/", probe: "ready")
    .WithBackendSettingsTrust("secondary", Cert("server-ca"))
    .WithHealthProbe("ready", "/synthetic-health", host: "backend", intervalSeconds: 1, timeoutSeconds: 2,
        unhealthyThreshold: 1, bodyContains: "synthetic-ready")
    .WithRewriteRuleSet("synthetic", Path.Combine(builder.AppHostDirectory, "synthetic-gateway-rewrite.json"))
    .WithRewriteRuleSet("header-only", Path.Combine(builder.AppHostDirectory, "synthetic-waf-header-rewrite.json"))
    .WithWafPolicy("global", Path.Combine(builder.AppHostDirectory, "synthetic-waf-global.json"))
    .WithWafPolicy("strict", Path.Combine(builder.AppHostDirectory, "synthetic-waf-strict.json"))
    .WithWafPolicy("detection", Path.Combine(builder.AppHostDirectory, "synthetic-waf-detection.json"))
    .WithGlobalWafPolicy("global")
    .WithCustomErrorPage(502, Path.Combine(builder.AppHostDirectory, "synthetic-error-global.html"))
    .WithCustomErrorPage(502, Path.Combine(builder.AppHostDirectory, "synthetic-error-strict.html"), "strict")
    .WithCustomErrorPage(400, Path.Combine(builder.AppHostDirectory, "synthetic-error-strict.html"), "strict")
    .WithRedirect("secure", targetListener: "strict")
    .WithRedirect("internal", 307, targetListener: "pass", targetHost: "pass.synthetic.test", includeQueryString: false)
    .WithRedirect("external", 302, targetUrl: "https://redirect.synthetic.test/base?fixed=1")
    .WithRoutingRule("http-rule", "redirect-http", 5, redirect: "secure")
    .WithRoutingRule("strict-rule", "strict", 10, "primary", "standard", "synthetic")
    .WithPathRule("strict-rule", 20, ["/redirect/*"], redirect: "internal")
    .WithPathRule("strict-rule", 30, ["/external/*"], redirect: "external")
    .WithPathRule("strict-rule", 10, ["/secondary/*"], "secondary", "secondary")
    .WithPathRule("strict-rule", 40, ["/synthetic-detection/*"], "primary", "standard", wafPolicy: "detection")
    .WithPathRule("strict-rule", 50, ["/synthetic-pre-rewrite/*"], "primary", "standard", "header-only")
    .WithRoutingRule("pass-rule", "pass", 20, "primary", "standard", "synthetic")
    .WithPathRule("pass-rule", 10, ["/secondary/*"], "secondary", "secondary")
    .WithExternalHttpsEndpoint()
    .WaitFor(gatewayA)
    .WaitFor(gatewayB);

IResourceBuilder<ContainerResource> AddGatewayFixture(string name, string instance) =>
    builder.AddDockerfile(name, root, "playground/GatewaySimulation/GatewaySimulation.Api/Dockerfile")
        .WithHttpsEndpoint(targetPort: 8443, name: "https", isProxied: false)
        .WithHttpEndpoint(targetPort: 8080, name: "health")
        .WithHttpHealthCheck("/health", endpointName: "health")
        .WithBindMount(Cert("backend"), "/certificates/server.pem", isReadOnly: true)
        .WithBindMount(Key("backend"), "/certificates/server.key", isReadOnly: true)
        .WithEnvironment("Gateway__ServerCertificate", "/certificates/server.pem")
        .WithEnvironment("Gateway__ServerKey", "/certificates/server.key")
        .WithEnvironment("SyntheticFixture__GatewayV2", "true")
        .WithEnvironment("SyntheticFixture__Instance", instance);

builder.AddDotnetProject("tests", "../GatewaySimulation.Tests/GatewaySimulation.Tests.csproj")
    .WithReference(appgw)
    .WithReference(gatewayV2)
    .WithReference(gatewayA.GetEndpoint("https"))
    .WithReference(gatewayB.GetEndpoint("https"))
    .WaitFor(gatewayV2)
    .WithReference(apim)
    .WithReference(backend.GetEndpoint("https"))
    .WithReference(fixtures.GetEndpoint("https"))
    .WithEnvironment("GatewaySimulation__CertificateDirectory", certificates)
    .WaitFor(appgw)
    .WithEnvironment("ASPIRE_INTEGRATION_TEST_MODE", "apphost")
    .WithArgs("--settings", "test.runsettings")
    .WithExplicitStart();

await builder.Build().RunAsync();
