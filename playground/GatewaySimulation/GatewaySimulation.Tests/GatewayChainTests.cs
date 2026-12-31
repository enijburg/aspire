using System.Net.Security;
using System.Security.Authentication;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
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
    private static string? _membershipFilePath;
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
        _membershipFilePath = Path.Combine(certificateDirectory, "synthetic-membership", "members.json");

        string Cert(string name) => Path.Combine(certificateDirectory, name + ".pem");
        string Key(string name) => Path.Combine(certificateDirectory, name + ".key");
        _roots = CertificateTrust.LoadRoots(Cert("server-ca"));
        foreach (var name in new[] { "alpha", "beta", "denied", "missing-key", "invalid-key", "duplicate-key", "expired", "untrusted", "other-peer", "appgw-peer", "apim-peer" })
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
            .WithResourceClient("policy-fixtures", "policy-fixtures", () => Handler("apim-peer"))
            .WithResourceClient("v2-alpha", "appgw-v2", () => Handler("alpha"))
            .WithResourceClient("v2-anonymous", "appgw-v2", () => Handler(null))
            .WithResourceClient("v2-tls12", "appgw-v2", () => Handler("alpha", SslProtocols.Tls12))
            .WithResourceClient("v2-tls13", "appgw-v2", () => Handler("alpha", SslProtocols.Tls13))
            .WithResourceClient("v2-beta", "appgw-v2", () => Handler("beta"))
            .WithResourceClient("v2-http", "appgw-v2", () => Handler(null),
                schemePreference: "http", endpointName: "redirect-http")
            .WithResourceClient("v2-a", "synthetic-gateway-a", () => Handler(null))
            .WithResourceClient("v2-b", "synthetic-gateway-b", () => Handler(null))
            .WithResourceClient("apim-health", "apim", () => new HttpClientHandler { UseProxy = false },
                schemePreference: "http", endpointName: "health");

        if (OperatingSystem.IsLinux())
        {
            testBuilder.WithResourceClient("v2-cipher-allowed", "appgw-v2", () => CipherHandler(TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256))
                .WithResourceClient("v2-cipher-rejected", "appgw-v2", () => CipherHandler(TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384));
        }

        try
        {
            _host = await testBuilder.BuildAsync(context.CancellationToken);
            await _host.StartAsync(context.CancellationToken);
            context.WriteLine(_host.FlushStartupLog());
            // The named topology excludes members until their first successful active probe.
            // A JWT challenge proves the authenticated ingress-to-APIM route is ready.
            using var readiness = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            readiness.CancelAfter(TimeSpan.FromSeconds(30));
            while (true)
            {
                using var response = await SendAsync("alpha", includeToken: false, cancellationToken: readiness.Token);
                if (response.StatusCode == HttpStatusCode.Unauthorized) break;
                Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
                await Task.Delay(TimeSpan.FromMilliseconds(200), readiness.Token);
            }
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
    public Task MissingClientCertificate_IsRejectedBeforeForwarding() => AssertIngressCertificateRejectedAsync("anonymous");

    [TracedTestMethod]
    public Task UntrustedCertificate_IsRejectedBeforeForwarding() => AssertIngressCertificateRejectedAsync("untrusted");

    [TracedTestMethod]
    public Task ExpiredCertificate_IsRejectedBeforeForwarding() => AssertIngressCertificateRejectedAsync("expired");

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

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task TokenExchange_PreservesBodyAndPublishesAuthenticatedSyntheticLog()
    {
        const string payload = """{"clientCode":"synthetic-client","message":"synthetic-payload"}""";
        using var response = await SendExchangeAsync("exchange", payload);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.Contains("X-Content-Type-Options"));
        var result = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.IsNotNull(result);
        Assert.AreEqual("synthetic-client", result["client"]?.ToString());
        Assert.AreEqual(payload, result["body"]?.ToString());
        Assert.IsFalse(result["subscriptionHeaderPresent"]!.GetValue<bool>());
        var log = await ReadLogAsync(response);
        Assert.AreEqual("synthetic-api", log["apiId"]?.ToString());
        Assert.AreEqual("synthetic-product", log["productId"]?.ToString());
        Assert.AreEqual(payload, log["requestBody"]?.ToString());
        Assert.AreEqual(200, log["statusCode"]!.GetValue<int>());
        Assert.IsFalse(log.ToJsonString().Contains("synthetic-access", StringComparison.Ordinal));
        Assert.IsFalse(log.ToJsonString().Contains("Bearer ", StringComparison.Ordinal));
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task TokenExchange_UsesQueryFallback()
    {
        using var response = await SendExchangeAsync("exchange", null, "?clientCode=synthetic-client");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TracedTestMethod(HttpStatusCode.BadRequest)]
    public async Task MissingSyntheticParameter_ShortCircuitsBeforeBackendAndOutbound()
    {
        using var response = await SendExchangeAsync("exchange", "{}");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual("Missing synthetic client code", await response.Content.ReadAsStringAsync());
        Assert.IsFalse(response.Headers.Contains("X-Policy-Request-Id"));
    }

    [TracedTestMethod(HttpStatusCode.BadGateway)]
    public async Task FailedTokenServiceResponse_IsRejectedWithoutForwarding()
    {
        using var response = await SendExchangeAsync("exchange", """{"clientCode":"synthetic-client"}""",
            access: "synthetic-invalid");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse(response.Headers.Contains("X-Policy-Request-Id"));
    }

    [TracedTestMethod(HttpStatusCode.InternalServerError)]
    public async Task MalformedTokenResponse_ExecutesOnErrorAndLogsOnlySanitizedMetadata()
    {
        using var response = await SendExchangeAsync("failure", """{"alternateCode":"synthetic-client"}""");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.AreEqual("Synthetic policy failure", await response.Content.ReadAsStringAsync());
        var log = await ReadLogAsync(response);
        Assert.AreEqual("inbound", log["section"]?.ToString());
        Assert.AreEqual("PolicyExecutionFailure", log["reason"]?.ToString());
        Assert.IsFalse(log.ContainsKey("requestBody"));
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task ValidJsonContent_IsForwardedUnchanged()
    {
        const string payload = """{"reference":"synthetic-reference","quantity":3}""";
        using var response = await SendExchangeAsync("validation", payload);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.AreEqual(payload, result!["body"]?.ToString());
    }

    [TracedTestMethod(HttpStatusCode.BadRequest)]
    public async Task InvalidJsonContent_IsRejectedAndExecutesOnError()
    {
        using var response = await SendExchangeAsync("validation", """{"reference":"synthetic-reference","quantity":"three"}""");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual("Synthetic policy failure", await response.Content.ReadAsStringAsync());
        var log = await ReadLogAsync(response);
        Assert.AreEqual("SchemaMismatch", log["reason"]?.ToString());
        Assert.IsFalse(log.ContainsKey("requestBody"));
    }

    [TracedTestMethod(HttpStatusCode.BadRequest)]
    public async Task OversizedJsonContent_IsRejectedByPolicyLimit()
    {
        var payload = "{\"reference\":\"" + new string('x', 1100) + "\",\"quantity\":3}";
        using var response = await SendExchangeAsync("validation", payload);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var log = await ReadLogAsync(response);
        Assert.AreEqual("SizeExceeded", log["reason"]?.ToString());
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task OperationPolicy_ValidatesAndMapsOriginalPathParameter()
    {
        const string payload = """{"reference":"synthetic-reference","quantity":3}""";
        using var client = _host!.CreateClient("alpha");
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/synthetic/synthetic-route");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
        request.Headers.Add("X-Test-Mode", "allowed");
        request.Headers.Add("X-Synthetic-Operation-Reference", "synthetic-spoof");
        request.Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("synthetic-put", response.Headers.GetValues("X-Synthetic-Operation").Single());
        var result = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.AreEqual(payload, result!["body"]?.ToString());
        Assert.AreEqual("synthetic-route", result["reference"]?.ToString());
    }

    [TracedTestMethod(HttpStatusCode.BadRequest)]
    public async Task OperationPolicy_InvalidBodyTriggersInheritedErrorPipeline()
    {
        using var client = _host!.CreateClient("alpha");
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/synthetic/synthetic-route");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
        request.Headers.Add("X-Test-Mode", "allowed");
        request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var log = await ReadLogAsync(response);
        Assert.AreEqual("SchemaMismatch", log["reason"]?.ToString());
    }

    [TracedTestMethod(HttpStatusCode.Unauthorized)]
    public async Task JwtRejection_ExecutesErrorPipelineAndRetainsChallenge()
    {
        using var response = await SendAsync("alpha", includeToken: false);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.IsTrue(response.Headers.WwwAuthenticate.Any(value => value.Scheme == "Bearer"));
        var log = await ReadLogAsync(response);
        Assert.AreEqual("TokenNotPresent", log["reason"]?.ToString());
    }

    [TracedTestMethod(HttpStatusCode.NotFound)]
    public async Task RegisteredOperation_RejectsUnmatchedMethod()
    {
        using var response = await SendAsync("alpha", path: "/api/synthetic/synthetic-route");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task NamedBackend_ComposedScopes_StreamLargeResponse()
    {
        using var response = await SendAsync("alpha", path: "/api/stream/large");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("synthetic-stream-api", response.Headers.GetValues("X-Synthetic-Stream").Single());
        Assert.AreEqual(1024 * 1024 + 64, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [TracedTestMethod(HttpStatusCode.ServiceUnavailable)]
    public async Task ExplicitForward_BackendErrorInvokesScopedErrorPolicy()
    {
        using var response = await SendAsync("alpha", path: "/api/stream/fail");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual("synthetic-forward", response.Headers.GetValues("X-Synthetic-Failure").Single());
        var log = await ReadLogAsync(response);
        Assert.AreEqual("BackendErrorStatus", log["reason"]?.ToString());
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task PartialBackendResponse_AbortsWithoutRunningOnError()
    {
        var id = Guid.NewGuid();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = _host!.CreateClient("alpha");
        using var fixture = _host.CreateClient("policy-fixtures");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/stream/partial");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
        request.Headers.Add("X-Test-Mode", "allowed");
        request.Headers.Add("X-Synthetic-Stream-Id", id.ToString());
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("synthetic-stream-api", response.Headers.GetValues("X-Synthetic-Stream").Single());
        Assert.IsFalse(response.Headers.Contains("X-Synthetic-Failure"));
        var requestId = response.Headers.GetValues("X-Policy-Request-Id").Single();
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        var prefix = new byte["synthetic-partial".Length];
        await body.ReadExactlyAsync(prefix, timeout.Token);
        Assert.AreEqual("synthetic-partial", System.Text.Encoding.UTF8.GetString(prefix));

        using var release = await fixture.PostAsync($"/synthetic/partial/{id}/abort", null, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, release.StatusCode);
        await Assert.ThrowsAsync<IOException>(async () =>
            await body.CopyToAsync(Stream.Null, timeout.Token));

        for (var attempt = 0; attempt < 10; attempt++)
        {
            using var log = await fixture.GetAsync("/synthetic/logs/" + requestId, timeout.Token);
            Assert.AreEqual(HttpStatusCode.NotFound, log.StatusCode);
            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task GatewayV2_RewritesCertificateAndRoutesUsingRewrittenPath()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/secondary/ready", HttpStatusCode.OK);
        using var response = await SendV2Async("v2-alpha", "strict.synthetic.test", "/switch?synthetic=original");
        TestActivityScope.ReportStatusCode(response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("synthetic-rewritten", response.Headers.GetValues("X-Synthetic-Response").Single());
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.IsNotNull(body);
        Assert.AreEqual("synthetic-b", body["instance"]?.ToString());
        Assert.AreEqual("/synthetic-target/rewritten", body["path"]?.ToString());
        Assert.AreEqual("?synthetic=rewritten", body["query"]?.ToString());
        Assert.AreEqual("synthetic-backend.test", body["host"]?.ToString());
        Assert.AreEqual("strict.synthetic.test", body["originalHost"]?.ToString());
        Assert.AreEqual("/switch?synthetic=original", body["originalUrl"]?.ToString());
        Assert.AreEqual("HTTP/1.1", body["protocol"]?.ToString());
        Assert.AreEqual("SUCCESS", body["verified"]?.ToString());
        Assert.AreEqual("synthetic-alpha", body["certificateKey"]?.ToString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(body["trace"]?.ToString()));
        Assert.AreNotEqual("spoof", body["trace"]?.ToString());
        Assert.AreNotEqual("spoof", body["forwarded"]?.ToString());
    }

    [TracedTestMethod(HttpStatusCode.OK)]
    public async Task GatewayV2_PassthroughDoesNotTrustSpoofedCertificateHeader()
    {
        await WaitForV2Async("v2-anonymous", "pass.synthetic.test", "/secondary/ready", HttpStatusCode.OK);
        using var response = await SendV2Async("v2-anonymous", "pass.synthetic.test", "/secondary/test");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.IsNotNull(body);
        Assert.AreEqual("NONE", body["verified"]?.ToString());
        Assert.AreEqual("", body["certificateKey"]?.ToString());
    }

    [TracedTestMethod]
    public async Task GatewayV2_StrictListenerRejectsMissingCertificate()
    {
        try
        {
            using var response = await SendV2Async("v2-anonymous", "strict.synthetic.test", "/secondary/test");
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        catch (HttpRequestException)
        {
            // Some TLS stacks reject a missing certificate before an HTTP response is possible.
        }
    }

    [TracedTestMethod(HttpStatusCode.GatewayTimeout)]
    public async Task GatewayV2_ResponseDeadlineReturns504()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        using var response = await SendV2Async("v2-alpha", "strict.synthetic.test", "/synthetic-slow");
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
    }

    [TracedTestMethod]
    public async Task GatewayV2_ActiveHealthProbeExcludesAndRestoresMembers()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/secondary/ready", HttpStatusCode.OK);
        using var a = _host!.CreateClient("v2-a");
        using var b = _host!.CreateClient("v2-b");
        try
        {
            using var downB = await b.PutAsync("/synthetic-health/0", null);
            Assert.AreEqual(HttpStatusCode.NoContent, downB.StatusCode);
            await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/secondary/ready", HttpStatusCode.BadGateway);
            using var strictError = await SendV2Async("v2-alpha", "strict.synthetic.test", "/secondary/ready");
            Assert.AreEqual(HttpStatusCode.BadGateway, strictError.StatusCode);
            Assert.AreEqual("text/html", strictError.Content.Headers.ContentType?.MediaType);
            StringAssert.Contains(await strictError.Content.ReadAsStringAsync(), "Synthetic strict listener error.");
            using var globalError = await SendV2Async("v2-anonymous", "pass.synthetic.test", "/secondary/ready");
            Assert.AreEqual(HttpStatusCode.BadGateway, globalError.StatusCode);
            StringAssert.Contains(await globalError.Content.ReadAsStringAsync(), "Synthetic global gateway error.");
            using var healthy = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready");
            Assert.AreEqual(HttpStatusCode.OK, healthy.StatusCode);
            var body = await healthy.Content.ReadFromJsonAsync<JsonObject>();
            Assert.AreEqual("synthetic-a", body?["instance"]?.ToString());
            using var downA = await a.PutAsync("/synthetic-health/0", null);
            Assert.AreEqual(HttpStatusCode.NoContent, downA.StatusCode);
            await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.BadGateway);
        }
        finally
        {
            using var upA = await a.PutAsync("/synthetic-health/1", null);
            using var upB = await b.PutAsync("/synthetic-health/1", null);
            Assert.AreEqual(HttpStatusCode.NoContent, upA.StatusCode);
            Assert.AreEqual(HttpStatusCode.NoContent, upB.StatusCode);
            await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/secondary/ready", HttpStatusCode.OK);
            await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        }
    }

    [TracedTestMethod]
    public async Task GatewayV2_ListenerAndPathRedirectsNeverContactBackend()
    {
        using var secure = await SendV2Async("v2-http", "strict.synthetic.test", "/sample?x=1");
        Assert.AreEqual(HttpStatusCode.MovedPermanently, secure.StatusCode);
        Assert.AreEqual("https://strict.synthetic.test:8443/sample?x=1", secure.Headers.Location?.AbsoluteUri);
        using var internalRedirect = await SendV2Async("v2-alpha", "strict.synthetic.test", "/redirect/page?x=1");
        Assert.AreEqual(HttpStatusCode.TemporaryRedirect, internalRedirect.StatusCode);
        Assert.AreEqual("https://pass.synthetic.test:8443/redirect/page", internalRedirect.Headers.Location?.AbsoluteUri);
        using var external = await SendV2Async("v2-alpha", "strict.synthetic.test", "/external/item?q=synthetic");
        Assert.AreEqual(HttpStatusCode.Found, external.StatusCode);
        Assert.AreEqual("https://redirect.synthetic.test/base/external/item?fixed=1&q=synthetic", external.Headers.Location?.AbsoluteUri);
    }

    [TracedTestMethod]
    public async Task GatewayV2_Http2FrontendUsesHttp11Backend()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        using var response = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready", version: HttpVersion.Version20);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(HttpVersion.Version20, response.Version);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.AreEqual("HTTP/1.1", body?["protocol"]?.ToString());
    }

    [TracedTestMethod]
    public async Task GatewayV2_WebSocketEchoTraversesGateway()
    {
        await WaitForV2Async("v2-anonymous", "pass.synthetic.test", "/ready", HttpStatusCode.OK);
        using var client = _host!.CreateClient("v2-anonymous");
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Host", "pass.synthetic.test");
        socket.Options.HttpVersion = HttpVersion.Version11;
        socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var address = new UriBuilder(client.BaseAddress!) { Scheme = "wss", Path = "/synthetic-ws" }.Uri;
        await socket.ConnectAsync(address, client, timeout.Token);
        var payload = "synthetic-echo"u8.ToArray();
        await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
        var received = new byte[128];
        var frame = await socket.ReceiveAsync(received.AsMemory(), timeout.Token);
        Assert.AreEqual(WebSocketMessageType.Text, frame.MessageType);
        Assert.IsTrue(frame.EndOfMessage);
        CollectionAssert.AreEqual(payload, received[..frame.Count]);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "synthetic-close", timeout.Token);
    }

    [TracedTestMethod]
    public async Task GatewayV2_AffinityAndDrainExpiry()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        using var initial = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready");
        var cookie = AffinityCookie(initial);
        var cookies = initial.Headers.GetValues("Set-Cookie").ToArray();
        Assert.IsTrue(cookies.Any(value => value.StartsWith("ApplicationGatewayAffinityCORS=", StringComparison.Ordinal) &&
            value.Contains("samesite=none", StringComparison.OrdinalIgnoreCase) && value.Contains("secure", StringComparison.OrdinalIgnoreCase)));
        var instance = (await initial.Content.ReadFromJsonAsync<JsonObject>())!["instance"]!.ToString();
        var member = instance == "synthetic-a" ? "a" : "b";
        var other = member == "a" ? "synthetic-b" : "synthetic-a";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (var index = 0; index < 3; index++)
        {
            using var sticky = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready", timeout.Token, cookie);
            Assert.AreEqual(instance, (await sticky.Content.ReadFromJsonAsync<JsonObject>(timeout.Token))?["instance"]?.ToString());
        }
        try
        {
            using var client = _host!.CreateClient("v2-alpha");
            using var request = new HttpRequestMessage(HttpMethod.Get, "/synthetic-drain-stream");
            request.Headers.Host = "strict.synthetic.test";
            request.Headers.Add("Cookie", cookie);
            using var streamResponse = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.AreEqual(HttpStatusCode.OK, streamResponse.StatusCode);
            using var reader = new StreamReader(await streamResponse.Content.ReadAsStreamAsync(timeout.Token));
            var first = new char["synthetic-start".Length];
            Assert.AreEqual(first.Length, await reader.ReadBlockAsync(first.AsMemory(), timeout.Token));
            Assert.AreEqual("synthetic-start", new string(first));
            WriteMembers(new Dictionary<string, string[]> { ["primary"] = [member] });
            // Wait for membership polling, then prove all new unbound traffic uses the other member.
            await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);
            for (var index = 0; index < 4; index++)
            {
                using var unbound = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready", timeout.Token);
                Assert.AreEqual(other, (await unbound.Content.ReadFromJsonAsync<JsonObject>(timeout.Token))?["instance"]?.ToString());
            }
            using var draining = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready", timeout.Token, cookie);
            Assert.AreEqual(instance, (await draining.Content.ReadFromJsonAsync<JsonObject>(timeout.Token))?["instance"]?.ToString());
            string remainder = "";
            try { remainder = await reader.ReadToEndAsync(timeout.Token); }
            catch (Exception exception) when (exception is IOException or HttpRequestException) { }
            Assert.IsFalse(remainder.Contains("synthetic-end", StringComparison.Ordinal));
            using var failover = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready", timeout.Token, cookie);
            Assert.AreEqual(other, (await failover.Content.ReadFromJsonAsync<JsonObject>(timeout.Token))?["instance"]?.ToString());
            Assert.AreNotEqual(cookie, AffinityCookie(failover));
        }
        finally
        {
            WriteMembers(new Dictionary<string, string[]>());
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        static string AffinityCookie(HttpResponseMessage response) => response.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith("ApplicationGatewayAffinity=", StringComparison.Ordinal)).Split(';')[0];
        static void WriteMembers(Dictionary<string, string[]> state)
        {
            var file = _membershipFilePath!;
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(state));
            File.Move(file + ".tmp", file, overwrite: true);
        }
    }

    [TracedTestMethod]
    public async Task GatewayV2_RevocationIsScopedToStrictListener()
    {
        try
        {
            using var rejected = await SendV2Async("v2-beta", "strict.synthetic.test", "/ready");
            Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
            StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "Synthetic strict listener error.");
        }
        catch (HttpRequestException)
        {
            // TLS stacks may reject negotiation before an HTTP response is possible.
        }
        using var allowed = await SendV2Async("v2-beta", "pass.synthetic.test", "/ready");
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
    }

    [TracedTestMethod]
    public async Task GatewayV2_BackendErrorIsNotReplacedByCustomPage()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        using var response = await SendV2Async("v2-alpha", "strict.synthetic.test", "/synthetic-backend-error");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual("Synthetic backend error.", await response.Content.ReadAsStringAsync());
    }

    [TracedTestMethod]
    public async Task GatewayV2_OnlyGatewayCanIssueAffinityCookies()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        using var success = await SendV2Async("v2-alpha", "strict.synthetic.test", "/synthetic-affinity-cookie");
        Assert.AreEqual(HttpStatusCode.OK, success.StatusCode);
        var cookies = success.Headers.GetValues("Set-Cookie").ToArray();
        Assert.AreEqual(3, cookies.Length);
        Assert.IsTrue(cookies.Any(value => value.StartsWith("SyntheticApplication=synthetic-value", StringComparison.Ordinal)));
        Assert.IsTrue(cookies.Any(value => value.StartsWith("ApplicationGatewayAffinity=", StringComparison.Ordinal)));
        Assert.IsTrue(cookies.Any(value => value.StartsWith("ApplicationGatewayAffinityCORS=", StringComparison.Ordinal)));
        Assert.IsFalse(cookies.Any(value => value.Contains("synthetic-spoof", StringComparison.Ordinal)));

        using var failure = await SendV2Async("v2-alpha", "strict.synthetic.test", "/synthetic-backend-error");
        Assert.AreEqual(HttpStatusCode.BadGateway, failure.StatusCode);
        var failureCookies = failure.Headers.GetValues("Set-Cookie").ToArray();
        Assert.AreEqual(1, failureCookies.Length);
        Assert.IsTrue(failureCookies[0].StartsWith("SyntheticApplication=synthetic-value", StringComparison.Ordinal));
    }

    [TracedTestMethod]
    public async Task GatewayV2_WafPolicyPrecedenceAndDetection()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        using var global = await SendV2Async("v2-http", "strict.synthetic.test", "/ready?synthetic-global-deny");
        Assert.AreEqual(HttpStatusCode.Forbidden, global.StatusCode);
        using var listenerOverride = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready?synthetic-global-deny");
        Assert.AreEqual(HttpStatusCode.OK, listenerOverride.StatusCode);
        using var blocked = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready?synthetic-observe", wafHeader: "SYNTHETIC-BLOCK");
        Assert.AreEqual(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.IsTrue(blocked.Headers.Contains("X-AppGW-Trace-Id"));
        using var allowed = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready", wafHeader: "synthetic-block", wafAllow: true);
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        using var detection = await SendV2Async("v2-alpha", "strict.synthetic.test", "/synthetic-detection/item", wafHeader: "synthetic-block");
        Assert.AreEqual(HttpStatusCode.OK, detection.StatusCode);
    }

    [TracedTestMethod]
    public async Task GatewayV2_WafUsesPreHeaderRewriteAndPostUrlRewrite()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        using var header = await SendV2Async("v2-alpha", "strict.synthetic.test", "/synthetic-pre-rewrite/item", wafHeader: "synthetic-block");
        Assert.AreEqual(HttpStatusCode.Forbidden, header.StatusCode);
        using var url = await SendV2Async("v2-alpha", "strict.synthetic.test", "/synthetic-waf-rewrite");
        Assert.AreEqual(HttpStatusCode.Forbidden, url.StatusCode);
    }

    [TracedTestMethod]
    public async Task GatewayV2_WafRateLimitRejectsOnlyMatchingRequests()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        using var first = await SendV2Async("v2-alpha", "strict.synthetic.test", "/synthetic-rate");
        using var second = await SendV2Async("v2-alpha", "strict.synthetic.test", "/synthetic-rate");
        using var third = await SendV2Async("v2-alpha", "strict.synthetic.test", "/synthetic-rate");
        using var unrelated = await SendV2Async("v2-alpha", "strict.synthetic.test", "/ready");
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, third.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, unrelated.StatusCode);
    }

    [TracedTestMethod]
    public async Task GatewayV2_TlsPolicyNegotiatesVersionsAndRejectsUnsupportedCipher()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        using var tls12 = await SendV2Async("v2-tls12", "strict.synthetic.test", "/ready");
        Assert.AreEqual(HttpStatusCode.OK, tls12.StatusCode);
        using var tls13 = await SendV2Async("v2-tls13", "pass.synthetic.test", "/ready");
        Assert.AreEqual(HttpStatusCode.OK, tls13.StatusCode);
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            using var rejected = await SendV2Async("v2-tls12", "pass.synthetic.test", "/ready");
        });
        if (OperatingSystem.IsLinux())
        {
            using var allowed = await SendV2Async("v2-cipher-allowed", "strict.synthetic.test", "/ready");
            Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
            await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                using var rejected = await SendV2Async("v2-cipher-rejected", "strict.synthetic.test", "/ready");
            });
        }
    }

    [TracedTestMethod]
    public async Task GatewayV2_WafBodyRulesAndLimitsPreserveForwardedPayload()
    {
        await WaitForV2Async("v2-alpha", "strict.synthetic.test", "/ready", HttpStatusCode.OK);
        const string form = "marker=synthetic-okay&payload=synthetic%2Bvalue";
        using var allowed = await PostBodyAsync("/synthetic-body", form, "application/x-www-form-urlencoded");
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        Assert.AreEqual(form, await allowed.Content.ReadAsStringAsync());
        using var raw = await PostBodyAsync("/synthetic-body", "marker=synthetic-raw-deny", "application/x-www-form-urlencoded");
        Assert.AreEqual(HttpStatusCode.Forbidden, raw.StatusCode);
        using var json = await PostBodyAsync("/synthetic-body", """{"marker":"synthetic-arg-deny"}""", "application/json");
        Assert.AreEqual(HttpStatusCode.Forbidden, json.StatusCode);
        var oversized = "marker=synthetic-okay&payload=" + new string('x', 3000);
        using var large = await PostBodyAsync("/synthetic-body", oversized, "application/x-www-form-urlencoded");
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        using var chunked = await PostBodyAsync("/synthetic-body", oversized, "application/x-www-form-urlencoded", chunked: true);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, chunked.StatusCode);
        using var bypass = await PostBodyAsync("/synthetic-body", oversized, "application/x-www-form-urlencoded", allow: true);
        Assert.AreEqual(HttpStatusCode.OK, bypass.StatusCode);
        Assert.AreEqual(oversized, await bypass.Content.ReadAsStringAsync());
        using var detection = await PostBodyAsync("/synthetic-detection/body", oversized, "application/x-www-form-urlencoded", chunked: true);
        Assert.AreEqual(HttpStatusCode.OK, detection.StatusCode);
        Assert.AreEqual(oversized, await detection.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> PostBodyAsync(string path, string body, string mediaType,
        bool chunked = false, bool allow = false)
    {
        using var client = _host!.CreateClient("v2-alpha");
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType)
        };
        request.Headers.Host = "strict.synthetic.test";
        if (chunked) request.Headers.TransferEncodingChunked = true;
        if (allow) request.Headers.Add("X-Synthetic-Waf-Mode", "synthetic-allow");
        return await client.SendAsync(request);
    }

    private static async Task WaitForV2Async(string clientName, string host, string path, HttpStatusCode expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!timeout.IsCancellationRequested)
        {
            using var response = await SendV2Async(clientName, host, path, timeout.Token);
            if (response.StatusCode == expected) return;
            await Task.Delay(TimeSpan.FromMilliseconds(200), timeout.Token);
        }
        Assert.Fail($"Gateway v2 failed to reach expected status {expected}.");
    }

    private static async Task<HttpResponseMessage> SendV2Async(string clientName, string host, string path,
        CancellationToken cancellationToken = default, string? cookie = null, Version? version = null,
        string? wafHeader = null, bool wafAllow = false)
    {
        using var client = _host!.CreateClient(clientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (wafHeader is not null) request.Headers.Add("X-Synthetic-Waf", wafHeader);
        if (wafAllow) request.Headers.Add("X-Synthetic-Waf-Mode", "synthetic-allow");
        if (version is not null)
        {
            request.Version = version;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }
        request.Headers.Add("X-Synthetic-Certificate-Key", "spoof");
        request.Headers.Add("X-Original-Host", "spoof");
        request.Headers.Add("X-AppGW-Trace-Id", "spoof");
        request.Headers.Add("X-Forwarded-For", "spoof");
        return await client.SendAsync(request, cancellationToken);
    }

    private static async Task<HttpResponseMessage> SendExchangeAsync(string scenario, string? body,
        string query = "", string access = "synthetic-access")
    {
        using var client = _host!.CreateClient("alpha");
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, "/api/test" + query);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
        request.Headers.Add("X-Test-Mode", "allowed");
        request.Headers.Add("X-Test-Scenario", scenario);
        request.Headers.Add("X-Synthetic-Subscription", access);
        if (body is not null) request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task<JsonObject> ReadLogAsync(HttpResponseMessage response)
    {
        var requestId = response.Headers.GetValues("X-Policy-Request-Id").Single();
        using var client = _host!.CreateClient("policy-fixtures");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!timeout.IsCancellationRequested)
        {
            using var log = await client.GetAsync("/synthetic/logs/" + requestId, timeout.Token);
            if (log.StatusCode == HttpStatusCode.OK)
                return (await log.Content.ReadFromJsonAsync<JsonObject>(timeout.Token))!;
            Assert.AreEqual(HttpStatusCode.NotFound, log.StatusCode);
            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
        throw new AssertFailedException("Expected a synthetic log delivery.");
    }

    private static HttpMessageHandler Handler(string? identity, SslProtocols protocols = SslProtocols.None)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            SslProtocols = protocols,
            ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
                CertificateTrust.ValidateServer(certificate, chain, errors, _roots)
        };
        if (identity is not null)
        {
            handler.ClientCertificates.Add(Clients[identity]);
        }
        return handler;
    }

    private static HttpMessageHandler CipherHandler(TlsCipherSuite cipher)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12,
                CipherSuitesPolicy = new CipherSuitesPolicy([cipher]),
                ClientCertificates = new X509CertificateCollection { Clients["alpha"] },
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                    CertificateTrust.ValidateServer(certificate, chain, errors, _roots)
            }
        };
    }

    private static async Task<HttpResponseMessage> SendAsync(string clientName,
        bool spoof = false, bool includePolicyHeader = true, string? token = null, bool includeToken = true, string path = "/api/test?ignored=true",
        CancellationToken cancellationToken = default)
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
        return await client.SendAsync(request, cancellationToken);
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

    private static async Task AssertIngressCertificateRejectedAsync(string name)
    {
        try
        {
            using var response = await SendAsync(name, spoof: true);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        catch (HttpRequestException)
        {
            // Some TLS implementations reject absent/invalid certificates during negotiation.
        }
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
