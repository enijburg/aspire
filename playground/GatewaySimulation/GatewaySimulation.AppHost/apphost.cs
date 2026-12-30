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
    .WithBackend(apim.GetEndpoint("https"))
    .WithServerCertificate(Cert("appgw"), Key("appgw"))
    .WithMutualTls()
    .WithTrustedClientCa(Cert("client-ca"))
    .WithSyntheticKeyHeader()
    .WithBackendTrust(Cert("server-ca"))
    .WithBackendClientCertificate(Cert("appgw-peer"), Key("appgw-peer"))
    .WithExternalHttpsEndpoint()
    .WaitFor(apim);

builder.AddDotnetProject("tests", "../GatewaySimulation.Tests/GatewaySimulation.Tests.csproj")
    .WithReference(appgw)
    .WithReference(apim)
    .WithReference(backend.GetEndpoint("https"))
    .WithReference(fixtures.GetEndpoint("https"))
    .WithEnvironment("GatewaySimulation__CertificateDirectory", certificates)
    .WaitFor(appgw)
    .WithEnvironment("ASPIRE_INTEGRATION_TEST_MODE", "apphost")
    .WithArgs("--settings", "test.runsettings")
    .WithExplicitStart();

await builder.Build().RunAsync();
