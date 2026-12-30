using System.Text;
using Aspire.ApiManagementSimulator;
using Aspire.GatewaySimulators;
using Microsoft.AspNetCore.Http;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class PolicyCompositionTests
{
    [TestMethod]
    public async Task ApiAndProductPolicies_InheritAndExpandFragments()
    {
        using var fixture = new Fixture();
        var options = new GatewayOptions
        {
            PolicyFragments = new() { ["synthetic-fragment"] = fixture.Write("fragment.xml",
                """<fragment><set-header name="X-Scope" exists-action="append"><value>fragment</value></set-header></fragment>""") },
            PolicyProducts = new() { ["synthetic-product"] = fixture.Write("product.xml",
                """<policies><inbound><base/><include-fragment fragment-id="synthetic-fragment"/></inbound></policies>""") },
            PolicyBackends = new() { ["synthetic-backend"] = "https://synthetic.invalid" },
            PolicyApis = new() { ["synthetic-api"] = new() { PathPrefix = "/api", ProductId = "synthetic-product",
                BackendId = "synthetic-backend", PolicyFile = fixture.Write("api.xml",
                """<policies><inbound><base/><set-header name="X-Scope" exists-action="append"><value>api</value></set-header><set-header name="X-Api"><value>@(context.Api.Id)</value></set-header></inbound></policies>""") } },
            PolicyOperations = new() { ["synthetic-operation"] = new() { Method = "GET", Path = "/api/test",
                ApiId = "synthetic-api", PolicyFile = fixture.Write("operation.xml",
                """<policies><inbound><base/><set-header name="X-Scope" exists-action="append"><value>operation</value></set-header><set-header name="X-Operation"><value>@(context.Operation.Id)</value></set-header></inbound></policies>""") } }
        };
        var policy = fixture.Policy("""
            <policies><inbound><set-header name="X-Scope"><value>global</value></set-header></inbound></policies>
            """, options);
        var http = Context();
        Assert.IsTrue(await policy.ApplyAsync(http));
        CollectionAssert.AreEqual(new[] { "global", "fragment", "api", "operation" },
            http.Request.Headers["X-Scope"].ToArray());
        Assert.AreEqual("synthetic-api", http.Request.Headers["X-Api"].ToString());
        Assert.AreEqual("synthetic-operation", http.Request.Headers["X-Operation"].ToString());
        var context = PolicyContext.Get(http);
        Assert.AreEqual("synthetic-backend", context.BackendId);
        Assert.AreEqual("synthetic-product", context.ProductId);
        Assert.IsTrue(policy.Describe().Any(line => line.Contains("product:synthetic-product/set-header", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Fragments_RejectCyclesEvenWhenUnused()
    {
        using var fixture = new Fixture();
        var options = new GatewayOptions { PolicyFragments = new()
        {
            ["synthetic-a"] = fixture.Write("a.xml", """<fragment><include-fragment fragment-id="synthetic-b"/></fragment>"""),
            ["synthetic-b"] = fixture.Write("b.xml", """<fragment><include-fragment fragment-id="synthetic-a"/></fragment>""")
        }};
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy("<policies/>", options));
    }

    [TestMethod]
    public void ApiRegistration_RejectsOperationOutsideApiPrefix()
    {
        using var fixture = new Fixture();
        var options = new GatewayOptions
        {
            PolicyApis = new() { ["synthetic-api"] = new() { PathPrefix = "/api/synthetic" } },
            PolicyOperations = new() { ["synthetic-op"] = new() { Method = "GET", Path = "/api/test", ApiId = "synthetic-api" } }
        };
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy("<policies/>", options));
    }

    [TestMethod]
    public async Task BackendSelection_OnlyAllowsRegisteredDestinations()
    {
        using var fixture = new Fixture();
        var options = new GatewayOptions { PolicyBackends = new() { ["synthetic-backend"] = "https://synthetic.invalid" } };
        var policy = fixture.Policy("""
            <policies><inbound><set-backend-service backend-id='@(context.Request.Url.Query.GetValueOrDefault("backend", ""))'/></inbound></policies>
            """, options);
        var http = Context();
        http.Request.QueryString = new QueryString("?backend=synthetic-backend");
        Assert.IsTrue(await policy.ApplyAsync(http));
        Assert.AreEqual("synthetic-backend", PolicyContext.Get(http).BackendId);
        http = Context();
        http.Request.QueryString = new QueryString("?backend=unregistered");
        Assert.IsFalse(await policy.ApplyAsync(http));
        Assert.AreEqual(502, http.Response.StatusCode);
    }

    [TestMethod]
    public async Task ForwardRequest_FailureExposesPolicyLocation()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <policies><backend><forward-request id="synthetic-forward" timeout-ms="250" fail-on-error-status-code="true"/></backend>
              <on-error><set-header name="X-Scope"><value>@(context.LastError.Scope)</value></set-header>
                <set-header name="X-Policy"><value>@(context.LastError.PolicyId)</value></set-header>
                <set-header name="X-Path"><value>@(context.LastError.Path)</value></set-header></on-error></policies>
            """);
        var http = Context();
        await policy.ExecuteAsync(http, async () =>
        {
            var context = PolicyContext.Get(http);
            Assert.AreEqual(TimeSpan.FromMilliseconds(250), context.ForwardOptions!.Timeout);
            http.Response.StatusCode = 503;
            Assert.IsFalse(await context.OnBackendHeaders!());
        }, supportsResponseHook: true);
        Assert.AreEqual(503, http.Response.StatusCode);
        Assert.AreEqual("global", http.Response.Headers["X-Scope"].ToString());
        Assert.AreEqual("synthetic-forward", http.Response.Headers["X-Policy"].ToString());
        Assert.AreEqual("backend[1]/forward-request[1]", http.Response.Headers["X-Path"].ToString());
    }

    [TestMethod]
    public void ForwardRequest_MustBeTerminalBackendStep()
    {
        using var fixture = new Fixture();
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy("""
            <policies><backend><forward-request/><set-header name="X-Test"><value>synthetic</value></set-header></backend></policies>
            """));
    }

    [TestMethod]
    public async Task HeaderOnlyOutbound_StreamIsNotBuffered()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <policies><outbound><set-header name="X-Stream"><value>synthetic</value></set-header></outbound>
              <on-error><set-body>Synthetic error</set-body></on-error></policies>
            """);
        var http = Context();
        using var output = new MemoryStream();
        http.Response.Body = output;
        await policy.ExecuteAsync(http, async () =>
        {
            Assert.AreSame(output, http.Response.Body);
            Assert.IsTrue(await PolicyContext.Get(http).OnBackendHeaders!());
            Assert.AreEqual("synthetic", http.Response.Headers["X-Stream"].ToString());
            await http.Response.Body.WriteAsync(new byte[1024 * 1024 + 64]);
        }, supportsResponseHook: true);
        Assert.AreEqual(1024 * 1024 + 64L, output.Length);
    }

    [TestMethod]
    public async Task StatusOnlyOutbound_StreamRemainsUnbuffered()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <policies><outbound><set-status code="201"/></outbound></policies>
            """);
        var http = Context();
        using var output = new MemoryStream();
        http.Response.Body = output;
        await policy.ExecuteAsync(http, async () =>
        {
            Assert.AreSame(output, http.Response.Body);
            Assert.IsTrue(await PolicyContext.Get(http).OnBackendHeaders!());
            Assert.AreEqual(201, http.Response.StatusCode);
            await http.Response.Body.WriteAsync(new byte[1024 * 1024 + 64]);
        }, supportsResponseHook: true);
        Assert.AreEqual(1024 * 1024 + 64L, output.Length);
    }

    [TestMethod]
    public async Task StatusOnlyOutbound_NoContentSuppressesBackendBody()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <policies><outbound><set-status code="204"/></outbound></policies>
            """);
        var http = Context();
        await policy.ExecuteAsync(http, async () =>
        {
            http.Response.ContentLength = 100;
            Assert.IsFalse(await PolicyContext.Get(http).OnBackendHeaders!());
        }, supportsResponseHook: true);
        Assert.AreEqual(204, http.Response.StatusCode);
        Assert.IsNull(http.Response.ContentLength);
    }

    [TestMethod]
    public async Task BodyDependentOutbound_RemainsBuffered()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <policies><outbound><set-header name="X-Body"><value>@(context.Response.Body.As&lt;string&gt;(preserveContent: true))</value></set-header></outbound></policies>
            """);
        var http = Context();
        using var output = new MemoryStream();
        http.Response.Body = output;
        await policy.ExecuteAsync(http, async () =>
        {
            Assert.AreNotSame(output, http.Response.Body);
            Assert.IsTrue(await PolicyContext.Get(http).OnBackendHeaders!());
            await http.Response.WriteAsync("synthetic");
        }, supportsResponseHook: true);
        Assert.AreEqual("synthetic", http.Response.Headers["X-Body"].ToString());
    }

    [TestMethod]
    public async Task ExplicitBufferResponse_HeaderOnlyOutbound_BuffersAtLimit()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <policies><backend><forward-request buffer-response="true"/></backend>
              <outbound><set-header name="X-Stage"><value>outbound</value></set-header></outbound>
              <on-error><set-header name="X-Error"><value>error</value></set-header></on-error></policies>
            """);
        var http = Context();
        using var output = new MemoryStream();
        http.Response.Body = output;
        var buffered = false;
        var outputLengthDuringForward = -1L;
        var outboundDuringForward = false;
        await policy.ExecuteAsync(http, async () =>
        {
            buffered = !ReferenceEquals(output, http.Response.Body);
            await PolicyContext.Get(http).OnBackendHeaders!();
            await http.Response.Body.WriteAsync(new byte[1024 * 1024]);
            outputLengthDuringForward = output.Length;
            outboundDuringForward = http.Response.Headers.ContainsKey("X-Stage");
        }, supportsResponseHook: true);
        Assert.IsTrue(buffered);
        Assert.AreEqual(0L, outputLengthDuringForward);
        Assert.IsFalse(outboundDuringForward);
        Assert.AreEqual(1024 * 1024L, output.Length);
        Assert.AreEqual(200, http.Response.StatusCode);
        Assert.AreEqual("outbound", http.Response.Headers["X-Stage"].ToString());
        Assert.IsFalse(http.Response.Headers.ContainsKey("X-Error"));
    }

    [TestMethod]
    public async Task ExplicitBufferResponse_OversizedResponse_RunsOnErrorOnce()
    {
        using var fixture = new Fixture();
        var policy = fixture.Policy("""
            <policies><backend><forward-request buffer-response="true"/></backend>
              <outbound><set-header name="X-Stage"><value>outbound</value></set-header></outbound>
              <on-error><set-header name="X-Error" exists-action="append"><value>@(context.LastError.Reason)</value></set-header>
                <set-body>Synthetic error</set-body></on-error></policies>
            """);
        var http = Context();
        using var output = new MemoryStream();
        http.Response.Body = output;
        var buffered = false;
        await policy.ExecuteAsync(http, async () =>
        {
            buffered = !ReferenceEquals(output, http.Response.Body);
            await PolicyContext.Get(http).OnBackendHeaders!();
            await http.Response.Body.WriteAsync(new byte[1024 * 1024]);
            await http.Response.Body.WriteAsync(new byte[1]);
        }, supportsResponseHook: true);
        Assert.IsTrue(buffered);
        Assert.AreEqual(502, http.Response.StatusCode);
        Assert.IsFalse(http.Response.Headers.ContainsKey("X-Stage"));
        CollectionAssert.AreEqual(new[] { "BodyLimitExceeded" }, http.Response.Headers["X-Error"].ToArray());
        Assert.AreEqual("Synthetic error", Encoding.UTF8.GetString(output.ToArray()));
    }

    private static DefaultHttpContext Context()
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("synthetic.invalid");
        http.Request.Method = "GET";
        http.Request.Path = "/api/test";
        return http;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("synthetic-composition-");
        internal string Write(string name, string content)
        {
            var path = Path.Combine(_directory.FullName, name);
            File.WriteAllText(path, content);
            return path;
        }

        internal InboundPolicy Policy(string content, GatewayOptions? options = null) =>
            InboundPolicy.Load(Write("policy.xml", content), null, options: options);

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
