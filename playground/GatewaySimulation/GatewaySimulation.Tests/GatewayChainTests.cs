using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using Aspire.GatewaySimulators;
using Aspire.Hosting.Testing;
using Aspire.Hosting.DevJwt;
using Aspire.Testing.MSTest;
using GatewaySimulation.AppHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry;

namespace GatewaySimulation.Tests;

[TestClass]
[DoNotParallelize]
public sealed class GatewayChainTests
{
    private static TestCertificates? _generatedCertificates;
    private static AspireIntegrationTestHost? _host;
    private static string? _jwtKeyPath;
    private static string? _devJwtKeyPath;
    private static X509Certificate2Collection _roots = [];
    private static readonly Dictionary<string, X509Certificate2> Clients = new(StringComparer.Ordinal);

    [ClassInitialize]
    public static async Task Initialize(TestContext context)
    {
        var certificateDirectory = Environment.GetEnvironmentVariable("GatewaySimulation__CertificateDirectory");
        if (string.IsNullOrEmpty(certificateDirectory))
        {
            _generatedCertificates = TestCertificates.Create();
            certificateDirectory = _generatedCertificates.RootDirectory;
        }

        _jwtKeyPath = Path.Combine(certificateDirectory, "jwt-signing.key");
        _devJwtKeyPath = Path.Combine(certificateDirectory, "dev-jwt-signing.key");

        string Cert(string name) => Path.Combine(certificateDirectory, name + ".pem");
        string Key(string name) => Path.Combine(certificateDirectory, name + ".key");
        _roots = CertificateTrust.LoadRoots(Cert("server-ca"));
        foreach (var name in new[] { "alpha", "beta", "denied", "missing-key", "invalid-key", "duplicate-key", "expired", "untrusted", "other-peer", "appgw-peer" })
        {
            Clients.Add(name, GatewayTls.LoadCertificate(Cert(name), Key(name)));
        }

        var testBuilder = AspireIntegrationTestHost.CreateBuilder()
            .WithActivitySource(TracedTestMethodAttribute.TestActivitySource.Name)
            .WithServiceDefaults(builder =>
            {
                builder.Services.AddServiceDiscovery();
                builder.Services.ConfigureHttpClientDefaults(client => client.AddServiceDiscovery());
                builder.Services.AddOpenTelemetry().UseOtlpExporter();
            })
            .WithStandaloneBuilder(ct => DistributedApplicationTestingBuilder.CreateAsync<AppHostMarker>(
                ["--GatewaySimulation:CertificateDirectory=" + certificateDirectory],
                ct));

        foreach (var identity in Clients.Keys)
        {
            var name = identity;
            testBuilder.WithResourceClient(name, "appgw", () => Handler(name));
        }
        testBuilder.WithResourceClient("anonymous", "appgw", () => Handler(null))
            .WithResourceClient("apim-trusted-peer", "apim", () => Handler("appgw-peer"))
            .WithResourceClient("apim-direct", "apim", () => Handler("other-peer"))
            .WithResourceClient("backend-direct", "backend", () => Handler("other-peer"))
            .WithResourceClient("apim-health", "apim", () => new HttpClientHandler { UseProxy = false },
                schemePreference: "http", endpointName: "health");

        try
        {
            _host = await testBuilder.BuildAsync(context.CancellationToken);
            await _host.StartAsync(context.CancellationToken);
            context.WriteLine(_host.FlushStartupLog());
        }
        catch
        {
            await Cleanup();
            throw;
        }
    }

    [ClassCleanup]
    public static async Task Cleanup()
    {
        try
        {
            if (_host is not null)
            {
                await _host.DisposeAsync();
                _host = null;
            }
        }
        finally
        {
            foreach (var certificate in Clients.Values)
            {
                certificate.Dispose();
            }
            Clients.Clear();
            foreach (var root in _roots)
            {
                root.Dispose();
            }
            _roots.Clear();
            _generatedCertificates?.Dispose();
            _generatedCertificates = null;
        }
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task ValidCertificate_PropagatesIdentityThroughBothGateways()
    {
        using var response = await SendAsync("alpha");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var identity = await response.Content.ReadFromJsonAsync<IdentityResponse>();
        Assert.IsNotNull(identity);
        Assert.AreEqual("synthetic-alpha", identity.SyntheticKey);
        Assert.AreEqual("synthetic-alpha", identity.BackendKey);
        Assert.AreEqual("simulated", identity.Policy);
        Assert.AreEqual("/identity", identity.Path);
        Assert.AreEqual(string.Empty, identity.Query);
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task DifferentClient_CannotInheritTheFirstClientsIdentity()
    {
        using var response = await SendAsync("beta");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var identity = await response.Content.ReadFromJsonAsync<IdentityResponse>();
        Assert.IsNotNull(identity);
        Assert.AreEqual("synthetic-beta", identity.SyntheticKey);
        Assert.AreEqual("synthetic-beta", identity.BackendKey);
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task SpoofedIdentityAndPolicyHeaders_AreReplaced()
    {
        using var response = await SendAsync("alpha", spoof: true);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var identity = await response.Content.ReadFromJsonAsync<IdentityResponse>();
        Assert.IsNotNull(identity);
        Assert.AreEqual("synthetic-alpha", identity.SyntheticKey);
        Assert.AreEqual("synthetic-alpha", identity.BackendKey);
        Assert.AreEqual("simulated", identity.Policy);
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task ApimIndependently_AcceptsExplicitlyTrustedPeer()
    {
        using var client = _host!.CreateClient("apim-trusted-peer");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/test");
        request.Headers.Add("X-Test-Mode", "allowed");
        request.Headers.Add("X-Synthetic-Key", "synthetic-beta");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
        using var response = await client.SendAsync(request);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var identity = await response.Content.ReadFromJsonAsync<IdentityResponse>();
        Assert.IsNotNull(identity);
        Assert.AreEqual("synthetic-beta", identity.SyntheticKey);
        Assert.AreEqual("synthetic-beta", identity.BackendKey);
    }

    [TracedTestMethod(HttpStatusCode.Forbidden)]
    public async Task ApimIndependently_RejectsMappedHeaderWithoutTrustedSource()
    {
        using var client = _host!.CreateClient("apim-trusted-peer");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/test");
        request.Headers.Add("X-Test-Mode", "allowed");
        request.Headers.Add("X-Backend-Key", "synthetic-beta");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
        using var response = await client.SendAsync(request);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TracedTestMethod(HttpStatusCode.Unauthorized)]
    public async Task MissingJwt_IsRejected()
    {
        using var response = await SendAsync("alpha", includeToken: false);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TracedTestMethod(HttpStatusCode.Unauthorized)]
    public async Task InvalidJwtAudience_IsRejected()
    {
        using var response = await SendAsync("alpha", token: CreateToken(audience: "wrong-audience"));
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TracedTestMethod(HttpStatusCode.TooManyRequests)]
    public async Task JwtSubject_HasIndependentRateLimit()
    {
        var token = CreateToken();
        using var first = await SendAsync("alpha", token: token);
        using var second = await SendAsync("alpha", token: token);
        using var throttled = await SendAsync("alpha", token: token);
        TestActivityScope.ReportStatusCode(throttled.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.IsNotNull(throttled.Headers.RetryAfter);
        using var independent = await SendAsync("alpha");
        Assert.AreEqual(HttpStatusCode.OK, independent.StatusCode);
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task SharedDevJwtFactoryToken_IsValidatedThroughBothGateways()
    {
        var token = JwtTokenFactory.CreateToken(File.ReadAllText(_devJwtKeyPath!),
            "gateway-simulation-issuer", "gateway-simulation-api", Guid.NewGuid().ToString("N"),
            TimeSpan.FromMinutes(5), scopes: ["access"]);
        using var response = await SendAsync("alpha", token: token);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TracedTestMethod(HttpStatusCode.TooManyRequests)]
    public async Task UnmatchedRoute_DoesNotConsumeJwtQuota()
    {
        var token = CreateToken();
        using var unmatched = await SendAsync("alpha", token: token, path: "/unmatched");
        Assert.AreEqual(HttpStatusCode.NotFound, unmatched.StatusCode);
        using var first = await SendAsync("alpha", token: token);
        using var second = await SendAsync("alpha", token: token);
        using var throttled = await SendAsync("alpha", token: token);
        TestActivityScope.ReportStatusCode(throttled.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, throttled.StatusCode);
    }

    [TracedTestMethod(HttpStatusCode.Forbidden)]
    public Task UnknownSyntheticKey_IsRejected() => AssertStatusAsync("denied", HttpStatusCode.Forbidden);

    [TracedTestMethod(HttpStatusCode.Forbidden)]
    public Task MissingSyntheticKey_IsRejected() => AssertStatusAsync("missing-key", HttpStatusCode.Forbidden);

    [TracedTestMethod(HttpStatusCode.Forbidden)]
    public Task MalformedSyntheticKey_IsRejected() => AssertStatusAsync("invalid-key", HttpStatusCode.Forbidden);

    [TracedTestMethod(HttpStatusCode.Forbidden)]
    public Task DuplicateSyntheticKey_IsRejected() => AssertStatusAsync("duplicate-key", HttpStatusCode.Forbidden);

    [TracedTestMethod(HttpStatusCode.BadRequest)]
    public async Task RequiredPolicyHeader_IsEnforced()
    {
        using var response = await SendAsync("alpha", includePolicyHeader: false);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TracedTestMethod]
    public Task MissingClientCertificate_IsRejectedAtTls() => AssertTlsRejectedAsync("anonymous");

    [TracedTestMethod]
    public Task UntrustedCertificate_IsRejectedAtTls() => AssertTlsRejectedAsync("untrusted");

    [TracedTestMethod]
    public Task ExpiredCertificate_IsRejectedAtTls() => AssertTlsRejectedAsync("expired");

    [TracedTestMethod]
    public Task DirectApimCall_WithOtherPeerCertificate_IsRejectedAtTls() => AssertTlsRejectedAsync("apim-direct");

    [TracedTestMethod]
    public Task DirectBackendCall_WithOtherPeerCertificate_IsRejectedAtTls() => AssertTlsRejectedAsync("backend-direct");

    [TracedTestMethod(HttpStatusCode.NotFound)]
    public async Task HealthPort_CannotForwardDataPlaneTraffic()
    {
        using var client = _host!.CreateClient("apim-health");
        using var response = await client.GetAsync("/api/identity");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static HttpMessageHandler Handler(string? identity)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
                CertificateTrust.ValidateServer(certificate, chain, errors, _roots)
        };
        if (identity is not null)
        {
            handler.ClientCertificates.Add(Clients[identity]);
        }
        return handler;
    }

    private static async Task<HttpResponseMessage> SendAsync(string clientName,
        bool spoof = false, bool includePolicyHeader = true, string? token = null, bool includeToken = true, string path = "/api/test?ignored=true")
    {
        using var client = _host!.CreateClient(clientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (includeToken)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? CreateToken());
        }
        if (includePolicyHeader)
        {
            request.Headers.Add("X-Test-Mode", "allowed");
        }
        if (spoof)
        {
            request.Headers.Add("X-Synthetic-Key", new[] { "synthetic-beta", "synthetic-denied" });
            request.Headers.Add("X-Policy-Applied", "untrusted");
            request.Headers.Add("X-Backend-Key", new[] { "synthetic-beta", "synthetic-denied" });
        }
        return await client.SendAsync(request);
    }

    private static string CreateToken(string audience = "gateway-simulation-api")
    {
        using var key = RSA.Create();
        key.ImportFromPem(File.ReadAllText(_jwtKeyPath!));
        // The RSA instance is disposed at the end of this method; do not cache its signing provider.
        var signingKey = new RsaSecurityKey(key)
        {
            CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
        };
        var now = DateTime.UtcNow;
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            "gateway-simulation-issuer", audience,
            [new Claim("sub", Guid.NewGuid().ToString("N")), new Claim("scope", "access")],
            now.AddMinutes(-1), now.AddMinutes(5),
            new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)));
    }

    private static async Task AssertStatusAsync(string name, HttpStatusCode expected)
    {
        using var response = await SendAsync(name);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(expected, response.StatusCode);
    }

    private static async Task AssertTlsRejectedAsync(string name)
    {
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            using var response = await SendAsync(name, spoof: true);
        });
    }

    private sealed record IdentityResponse(string SyntheticKey, string BackendKey, string Policy, string Query, string Path);
}
