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
    .WithEnvironment("Gateway__TrustedClientCertificate", "/certificates/trusted-client.pem");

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
    .WithPolicyFile(policyPath)
    .WaitFor(backend);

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
    .WithEnvironment("GatewaySimulation__CertificateDirectory", certificates)
    .WaitFor(appgw)
    .WithEnvironment("ASPIRE_INTEGRATION_TEST_MODE", "apphost")
    .WithArgs("--settings", "test.runsettings")
    .WithExplicitStart();

await builder.Build().RunAsync();
