using System.Security.Cryptography;
using System.Text;
using Aspire.ApiManagementSimulator;
using Aspire.GatewaySimulators;
using Microsoft.AspNetCore.Http;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class PolicyCorrectnessTests
{
    private const string ErrorMarker = """
        <set-header name="X-Error-Source"><value>@(context.LastError.Source)</value></set-header>
        <set-header name="X-Error-Reason"><value>@(context.LastError.Reason)</value></set-header>
        """;

    [TestMethod]
    public async Task InvalidJwt_BeforeBodyCapture_ExecutesOnErrorAndPreservesChallenge()
    {
        using var fixture = new Fixture();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var policy = fixture.Policy($"""
            <validate-jwt header-name="Authorization" require-scheme="Bearer">
              <issuer-signing-keys><key>{key}</key></issuer-signing-keys>
              <audiences><audience>synthetic-api</audience></audiences>
              <issuers><issuer>synthetic-issuer</issuer></issuers>
            </validate-jwt>
            <set-variable name="body" value='@(context.Request.Body.As&lt;string&gt;(preserveContent: true))'/>
            """, onError: ErrorMarker);
        var http = Context();
        using var body = new MemoryStream(new byte[1024 * 1024 + 1]);
        http.Request.Body = body;
        http.Request.ContentLength = body.Length;
        await policy.ExecuteAsync(http, () => throw new AssertFailedException("JWT rejection must stop forwarding."));
        Assert.AreEqual(401, http.Response.StatusCode);
        Assert.AreEqual("Bearer", http.Response.Headers.WWWAuthenticate.ToString());
        Assert.AreEqual("validate-jwt", http.Response.Headers["X-Error-Source"].ToString());
        Assert.AreEqual("TokenNotPresent", http.Response.Headers["X-Error-Reason"].ToString());
        Assert.AreEqual(0L, body.Position);
    }

    [TestMethod]
    public async Task HeaderAndRateRejections_UseSharedErrorPipeline()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <check-header name="X-Synthetic-Mode"/>
            <rate-limit-by-key calls="1" renewal-period="60" counter-key="synthetic" remaining-calls-header-name="X-Remaining"/>
            """, onError: ErrorMarker);
        var missing = Context();
        await policy.ExecuteAsync(missing, () => throw new AssertFailedException("Header rejection must stop forwarding."));
        Assert.AreEqual(403, missing.Response.StatusCode);
        Assert.AreEqual("HeaderNotFound", missing.Response.Headers["X-Error-Reason"].ToString());

        var allowed = Context();
        allowed.Request.Headers["X-Synthetic-Mode"] = "test";
        Assert.IsTrue(await policy.ApplyAsync(allowed));
        var blocked = Context();
        blocked.Request.Headers["X-Synthetic-Mode"] = "test";
        await policy.ExecuteAsync(blocked, () => throw new AssertFailedException("Rate rejection must stop forwarding."));
        Assert.AreEqual(429, blocked.Response.StatusCode);
        Assert.IsTrue(blocked.Response.Headers.ContainsKey("Retry-After"));
        Assert.AreEqual("0", blocked.Response.Headers["X-Remaining"].ToString());
        Assert.AreEqual("RateLimitExceeded", blocked.Response.Headers["X-Error-Reason"].ToString());
    }

    [TestMethod]
    public async Task FailedErrorHandler_PreservesInitialRejection()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <check-header name="X-Synthetic-Mode" failed-check-httpcode="403" failed-check-error-message="Synthetic denial"/>
            """, onError: """
            <set-variable name="body" value='@(context.Request.Body.As&lt;string&gt;(preserveContent: true))'/>
            """);
        var http = Context();
        using var output = new MemoryStream();
        http.Response.Body = output;
        using var oversized = new MemoryStream(new byte[1024 * 1024 + 1]);
        http.Request.Body = oversized;
        http.Request.ContentLength = oversized.Length;
        await policy.ExecuteAsync(http, () => throw new AssertFailedException("Rejected request must not be forwarded."));
        Assert.AreEqual(403, http.Response.StatusCode);
        Assert.AreEqual("Synthetic denial", Encoding.UTF8.GetString(output.ToArray()));
        Assert.AreEqual("check-header", PolicyContext.Get(http).LastError!.Source);
    }

    [TestMethod]
    public async Task UnselectedBodyBranch_DoesNotReadOrRejectOversizedBody()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <choose><when condition="@(false)">
              <set-variable name="body" value='@(context.Request.Body.As&lt;string&gt;(preserveContent: true))'/>
            </when></choose>
            """);
        var http = Context();
        using var body = new MemoryStream(new byte[1024 * 1024 + 1]);
        http.Request.Body = body;
        http.Request.ContentLength = body.Length;
        var forwarded = false;
        await policy.ExecuteAsync(http, () =>
        {
            Assert.AreSame(body, http.Request.Body);
            Assert.AreEqual(0L, body.Position);
            forwarded = true;
            return Task.CompletedTask;
        });
        Assert.IsTrue(forwarded);
        Assert.AreEqual(200, http.Response.StatusCode);
    }

    [TestMethod]
    public async Task PostForwardBodyCapture_OnlyRejectsWhenActuallyRequested()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("", outbound: """
            <choose><when condition="@(context.Response.StatusCode == 200)">
              <set-variable name="captured" value='@(context.Request.Body.As&lt;string&gt;(preserveContent: true))'/>
              <set-header name="X-Captured"><value>@((string)context.Variables["captured"])</value></set-header>
            </when></choose>
            """);
        var ignored = Context();
        using var huge = new MemoryStream(new byte[1024 * 1024 + 1]);
        ignored.Request.Body = huge;
        ignored.Request.ContentLength = huge.Length;
        await policy.ExecuteAsync(ignored, async () =>
        {
            await ignored.Request.Body.CopyToAsync(Stream.Null);
            ignored.Response.StatusCode = 201;
        });
        Assert.AreEqual(201, ignored.Response.StatusCode);
        Assert.AreSame(huge, ignored.Request.Body);

        var captured = Context("synthetic-body");
        await policy.ExecuteAsync(captured, () => captured.Request.Body.CopyToAsync(Stream.Null));
        Assert.AreEqual("synthetic-body", captured.Response.Headers["X-Captured"].ToString());

        var rejected = Context();
        huge.Position = 0;
        rejected.Request.Body = huge;
        rejected.Request.ContentLength = huge.Length;
        await policy.ExecuteAsync(rejected, () => rejected.Request.Body.CopyToAsync(Stream.Null));
        Assert.AreEqual(502, rejected.Response.StatusCode);
    }

    [TestMethod]
    [DataRow("""@(context . Request . Headers.GetValueOrDefault("X-Synthetic-Untrusted", ""))""")]
    [DataRow("""@{ var request = context.Request; return request.Headers.GetValueOrDefault("X-Synthetic-Untrusted", ""); }""")]
    [DataRow("""@((context.Request).Headers.GetValueOrDefault("X-Synthetic-Untrusted", ""))""")]
    public void HeaderTrust_IsCheckedStructurally(string expression)
    {
        using var fixture = new Fixture();
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy(
            $"<set-header name='X-Backend-Key'><value>{expression}</value></set-header>", protectedHeader: "X-Synthetic-Key"));
    }

    [TestMethod]
    public async Task TrustedMapping_AllowsEquivalentSyntax()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <set-header name="X-Backend-Key"><value>@(context . Request . Headers . GetValueOrDefault("X-Synthetic-Key", ""))</value></set-header>
            """, protectedHeader: "X-Synthetic-Key");
        var http = Context();
        http.Request.Headers["X-Synthetic-Key"] = "synthetic-alpha";
        http.Request.Headers["X-Backend-Key"] = "synthetic-spoof";
        Assert.IsTrue(await policy.ApplyAsync(http));
        Assert.AreEqual("synthetic-alpha", http.Request.Headers["X-Backend-Key"].ToString());
    }

    [TestMethod]
    public void ReturnResponse_RejectsProtectedHeaderMutation()
    {
        using var fixture = new Fixture();
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy(
            """<return-response><set-header name="x-synthetic-key"><value>synthetic-spoof</value></set-header></return-response>""",
            protectedHeader: "X-Synthetic-Key"));
    }

    [TestMethod]
    public async Task OutboundReturnResponse_ReplacesBackendHeadersAndBody()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("", outbound: """
            <return-response><set-status code="403"/><set-header name="X-New"><value>synthetic</value></set-header>
              <set-body>Synthetic denial</set-body></return-response>
            """, onError: ErrorMarker);
        var http = Context();
        using var output = new MemoryStream();
        http.Response.Body = output;
        await policy.ExecuteAsync(http, async () =>
        {
            http.Response.Headers.SetCookie = "synthetic=session";
            http.Response.Headers["X-Backend-Only"] = "synthetic";
            await http.Response.WriteAsync("synthetic backend payload");
        });
        Assert.AreEqual(403, http.Response.StatusCode);
        Assert.AreEqual("Synthetic denial", Encoding.UTF8.GetString(output.ToArray()));
        Assert.AreEqual("synthetic", http.Response.Headers["X-New"].ToString());
        Assert.IsFalse(http.Response.Headers.ContainsKey("Set-Cookie"));
        Assert.IsFalse(http.Response.Headers.ContainsKey("X-Backend-Only"));
        Assert.IsFalse(http.Response.Headers.ContainsKey("X-Error-Source"));
    }

    [TestMethod]
    public async Task Operations_SelectMethodAndPath_InheritParentAndShareCounters()
    {
        using var fixture = new Fixture();
        var opFile = fixture.Write("synthetic-op.xml", """
            <policies><inbound><base/>
              <set-header name="X-Reference"><value>@(context.Request.MatchedParameters["reference"])</value></set-header>
              <set-header name="X-Operation"><value>@(context.Operation.Id)</value></set-header>
              <rewrite-uri template="/changed"/>
            </inbound><outbound>
              <set-header name="X-Order"><value>local-before</value></set-header>
              <base/>
              <set-header name="X-Order" exists-action="append"><value>local-after</value></set-header>
            </outbound></policies>
            """);
        var options = new GatewayOptions { PolicyOperations = new()
        {
            ["synthetic-put"] = new() { Method = "PUT", Path = "/api/synthetic/{reference}", PolicyFile = opFile },
            ["synthetic-get"] = new() { Method = "GET", Path = "/api/synthetic/fixed" },
            ["synthetic-fixed"] = new() { Method = "PUT", Path = "/api/synthetic/fixed" }
        }};
        var policy = fixture.Policy("""
            <rate-limit-by-key calls="2" renewal-period="60" counter-key="synthetic"/>
            <set-header name="X-Parent"><value>synthetic</value></set-header>
            """, outbound: """<set-header name="X-Order" exists-action="append"><value>parent</value></set-header>""",
            onError: ErrorMarker, options: options);
        var unmatched = Context(method: "POST", path: "/api/synthetic/example");
        await policy.ExecuteAsync(unmatched, () => throw new AssertFailedException("Unmatched operation must not forward."));
        Assert.AreEqual(404, unmatched.Response.StatusCode);

        var matched = Context(method: "PUT", path: "/api/synthetic/example");
        await policy.ExecuteAsync(matched, () =>
        {
            Assert.AreEqual("synthetic", matched.Request.Headers["X-Parent"].ToString());
            Assert.AreEqual("example", matched.Request.Headers["X-Reference"].ToString());
            Assert.AreEqual("synthetic-put", matched.Request.Headers["X-Operation"].ToString());
            Assert.AreEqual("/changed", matched.Request.Path.Value);
            return Task.CompletedTask;
        });
        Assert.AreEqual(200, matched.Response.StatusCode);
        CollectionAssert.AreEqual(new[] { "local-before", "parent", "local-after" }, matched.Response.Headers["X-Order"].ToArray());

        var fixedPath = Context(method: "PUT", path: "/api/synthetic/fixed");
        Assert.IsTrue(await policy.ApplyAsync(fixedPath));
        Assert.AreEqual("synthetic-fixed", PolicyContext.Get(fixedPath).OperationId);
        var throttled = Context(method: "GET", path: "/api/synthetic/fixed");
        Assert.IsFalse(await policy.ApplyAsync(throttled));
        Assert.AreEqual(429, throttled.Response.StatusCode);
    }

    [TestMethod]
    public void Operations_RejectAmbiguityAndMissingInheritedIngress()
    {
        using var fixture = new Fixture();
        var options = new GatewayOptions { PolicyOperations = new()
        {
            ["synthetic-first"] = new() { Method = "PUT", Path = "/api/{first}/fixed" },
            ["synthetic-second"] = new() { Method = "PUT", Path = "/api/fixed/{second}" }
        }};
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy("", options: options));
        options.PolicyOperations.Remove("synthetic-second");
        options.PolicyOperations["synthetic-first"].PolicyFile = fixture.Write("unsafe.xml",
            """<policies><inbound><set-header name="X-Test"><value>synthetic</value></set-header></inbound></policies>""");
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy("""<check-header name="X-Synthetic-Mode"/>""", options: options));
    }

    [TestMethod]
    [DataRow("#/components/schemas/Envelope")]
    [DataRow("#/components/schemas/Envelope/properties/quantity")]
    public void EmbeddedSchemaResource_CannotBeSelectedOrTraversed(string reference)
    {
        using var fixture = new Fixture();
        var schema = fixture.Write("synthetic.json", """
            {"$defs":{"quantity":{"type":"string"}},"components":{"schemas":{"Envelope":{
            "$id":"https://synthetic.invalid/envelope","$defs":{"quantity":{"type":"integer"}},
            "type":"object","properties":{"quantity":{"$ref":"#/$defs/quantity"}}}}}}
            """);
        var options = new GatewayOptions { PolicySchemaFiles = new() { ["synthetic"] = schema } };
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy($"""
            <validate-content unspecified-content-type-action="prevent" max-size="1024" size-exceeded-action="prevent">
              <content type="application/json" validate-as="json" schema-id="synthetic" schema-ref="{reference}" action="prevent"/>
            </validate-content>
            """, options: options));
    }

    private static DefaultHttpContext Context(string? body = null, string method = "POST", string path = "/api/test")
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("synthetic.invalid");
        http.Request.Method = method;
        http.Request.Path = path;
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            http.Request.Body = new MemoryStream(bytes);
            http.Request.ContentLength = bytes.Length;
        }
        return http;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("synthetic-correctness-");
        internal string Write(string name, string content)
        {
            var path = Path.Combine(_directory.FullName, name);
            File.WriteAllText(path, content);
            return path;
        }

        internal InboundPolicy Policy(string inbound, string outbound = "", string onError = "",
            string? protectedHeader = null, GatewayOptions? options = null) =>
            InboundPolicy.Load(Write("policy.xml",
                $"<policies><inbound>{inbound}</inbound><outbound>{outbound}</outbound><on-error>{onError}</on-error></policies>"),
                protectedHeader, options: options);

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
