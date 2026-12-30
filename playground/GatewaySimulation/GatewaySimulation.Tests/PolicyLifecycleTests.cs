using System.Text;
using Aspire.ApiManagementSimulator;
using Aspire.GatewaySimulators;
using Microsoft.AspNetCore.Http;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class PolicyLifecycleTests
{
    [TestMethod]
    public async Task VariablesAndChoose_UseFirstMatchAndRequestLocalState()
    {
        using var config = new PolicyFile("""
            <policies><inbound>
              <set-variable name="enabled" value='@("{{Enabled}}".Equals("true", StringComparison.OrdinalIgnoreCase))'/>
              <set-variable name="code" value='@{ var value = ""; if (context.Request.Body != null) { value = context.Request.Body.As&lt;JObject&gt;(preserveContent: true)["clientCode"]?.ToString(); } if (string.IsNullOrEmpty(value)) { value = context.Request.Url.Query.GetValueOrDefault("clientCode", "fallback"); } return value; }'/>
              <choose>
                <when condition='@(context.Variables.GetValueOrDefault&lt;bool&gt;("enabled", false))'>
                  <set-header name="X-Result" exists-action="override"><value>@((string)context.Variables["code"])</value></set-header>
                </when>
                <when condition="@(true)"><set-header name="X-Result"><value>second</value></set-header></when>
                <otherwise><set-header name="X-Result"><value>fallback</value></set-header></otherwise>
              </choose>
            </inbound></policies>
            """);
        var options = new GatewayOptions { NamedValues = new() { ["Enabled"] = "true" } };
        var policy = InboundPolicy.Load(config.Path, null, options: options);
        var first = Context("""{"clientCode":"synthetic-body"}""");
        Assert.IsTrue(await policy.ApplyAsync(first));
        Assert.AreEqual("synthetic-body", first.Request.Headers["X-Result"].ToString());
        Assert.AreEqual(0L, first.Request.Body.Position);
        using var reader = new StreamReader(first.Request.Body);
        Assert.AreEqual("""{"clientCode":"synthetic-body"}""", await reader.ReadToEndAsync());
        var second = Context();
        second.Request.QueryString = new("?clientCode=synthetic-query");
        Assert.IsTrue(await policy.ApplyAsync(second));
        Assert.AreEqual("synthetic-query", second.Request.Headers["X-Result"].ToString());
    }

    [TestMethod]
    public async Task OversizedRequestBody_StopsBeforeBackend()
    {
        using var config = new PolicyFile("""
            <policies><inbound><set-variable name="payload" value='@(context.Request.Body?.As&lt;string&gt;(preserveContent: true))'/>
            </inbound></policies>
            """);
        var context = Context(new string('x', 1024 * 1024 + 1));
        await InboundPolicy.Load(config.Path, null).ExecuteAsync(context,
            () => throw new AssertFailedException("Oversized body must not be forwarded."));
        Assert.AreEqual(413, context.Response.StatusCode);
    }

    [TestMethod]
    public async Task NamedValue_IsDataNotExecutableSource()
    {
        using var config = new PolicyFile("""
            <policies><inbound><set-variable name="value" value='@("{{SyntheticValue}}")'/>
            <set-header name="X-Result"><value>@((string)context.Variables["value"])</value></set-header>
            </inbound></policies>
            """);
        const string data = "\" + System.IO.File.ReadAllText(\"synthetic\") + \"";
        var options = new GatewayOptions { NamedValues = new() { ["SyntheticValue"] = data } };
        var context = Context();
        Assert.IsTrue(await InboundPolicy.Load(config.Path, null, options: options).ApplyAsync(context));
        Assert.AreEqual(data, context.Request.Headers["X-Result"].ToString());
        Assert.ThrowsExactly<InvalidOperationException>(() => InboundPolicy.Load(config.Path, null));
    }

    [TestMethod]
    [DataRow("@(System.IO.File.ReadAllText(&quot;synthetic&quot;))")]
    [DataRow("@(context.GetType())")]
    [DataRow("@{ while(true) { } return &quot;value&quot;; }")]
    [DataRow("@(new System.Net.Http.HttpClient())")]
    [DataRow("@(context.Request.Body.As&lt;string&gt;(preserveContent: false))")]
    [DataRow("@(unknownIdentifier)")]
    public void UnsupportedExpressions_FailAtStartup(string value)
    {
        using var config = new PolicyFile("<policies><inbound><set-variable name='test' value='" + value + "'/></inbound></policies>");
        Assert.ThrowsExactly<InvalidOperationException>(() => InboundPolicy.Load(config.Path, null));
    }

    [TestMethod]
    public async Task BackendAndOutbound_RunInOrderAndTransformBufferedResponse()
    {
        using var config = new PolicyFile("""
            <policies>
              <inbound><set-body>@("synthetic-replacement")</set-body></inbound>
              <backend><set-header name="X-Stage"><value>backend</value></set-header></backend>
              <outbound>
                <set-header name="X-Result" exists-action="append"><value>second</value></set-header>
                <set-header name="X-Result" exists-action="skip"><value>ignored</value></set-header>
                <set-status code="201" reason="Created"/>
                <set-body>@("wrapped:" + context.Response.Body.As&lt;string&gt;(preserveContent: true))</set-body>
              </outbound>
              <on-error><set-status code="500"/></on-error>
            </policies>
            """);
        var context = Context("old");
        using var output = new MemoryStream();
        context.Response.Body = output;
        await InboundPolicy.Load(config.Path, null).ExecuteAsync(context, async () =>
        {
            Assert.AreEqual("backend", context.Request.Headers["X-Stage"].ToString());
            using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
            Assert.AreEqual("synthetic-replacement", await reader.ReadToEndAsync());
            context.Response.Headers["X-Result"] = "first";
            await context.Response.WriteAsync("synthetic-backend");
        });
        Assert.AreEqual(201, context.Response.StatusCode);
        CollectionAssert.AreEqual(new[] { "first", "second" }, context.Response.Headers["X-Result"].ToArray());
        Assert.AreEqual("wrapped:synthetic-backend", Encoding.UTF8.GetString(output.ToArray()));
        Assert.AreEqual(output.Length, context.Response.ContentLength.GetValueOrDefault());
    }

    [TestMethod]
    public async Task OnError_RunsForFailuresButNotForNormalBackendErrors()
    {
        using var config = new PolicyFile("""
            <policies><outbound><set-header name="X-Stage"><value>outbound</value></set-header></outbound>
            <on-error><set-header name="X-Stage"><value>@(context.LastError.Section)</value></set-header>
            <set-body>Synthetic failure</set-body></on-error></policies>
            """);
        var policy = InboundPolicy.Load(config.Path, null);
        var normal = Context();
        await policy.ExecuteAsync(normal, () => { normal.Response.StatusCode = 500; return Task.CompletedTask; });
        Assert.AreEqual("outbound", normal.Response.Headers["X-Stage"].ToString());
        var error = Context();
        using var output = new MemoryStream();
        error.Response.Body = output;
        await policy.ExecuteAsync(error, () => throw new InvalidOperationException("private-test-value"));
        Assert.AreEqual(500, error.Response.StatusCode);
        Assert.AreEqual("backend", error.Response.Headers["X-Stage"].ToString());
        Assert.AreEqual("Synthetic failure", Encoding.UTF8.GetString(output.ToArray()));
    }

    [TestMethod]
    public async Task ReturnResponse_ShortCircuitsAllRemainingStages()
    {
        using var config = new PolicyFile("""
            <policies><inbound><choose><when condition="@(true)"><return-response>
              <set-status code="400" reason="Bad Request"/><set-body>@("synthetic-denial")</set-body>
            </return-response></when></choose></inbound>
            <outbound><set-header name="X-Unexpected"><value>outbound</value></set-header></outbound>
            <on-error><set-header name="X-Unexpected"><value>on-error</value></set-header></on-error></policies>
            """);
        var context = Context();
        using var output = new MemoryStream();
        context.Response.Body = output;
        await InboundPolicy.Load(config.Path, null).ExecuteAsync(context,
            () => throw new AssertFailedException("Backend must not be invoked."));
        Assert.AreEqual(400, context.Response.StatusCode);
        Assert.IsFalse(context.Response.Headers.ContainsKey("X-Unexpected"));
        Assert.AreEqual("synthetic-denial", Encoding.UTF8.GetString(output.ToArray()));
    }

    [TestMethod]
    public async Task SecondaryDestinations_RequireExactOriginAndPath()
    {
        await using var services = new PolicyServices(new GatewayOptions
        {
            PolicyEndpoints = new() { ["Synthetic"] = "https://fixture.invalid/synthetic" }
        }, TimeProvider.System);
        Assert.AreEqual("https://fixture.invalid/synthetic/token", services.Authorize("https://fixture.invalid/synthetic/token").AbsoluteUri);
        foreach (var url in new[] { "http://fixture.invalid/synthetic", "https://fixture.invalid/other",
                     "https://fixture.invalid/synthetic-elsewhere", "https://fixture.invalid:444/synthetic",
                     "https://fixture.invalid@other.invalid/synthetic", "https://fixture.invalid/synthetic/%2fother" })
            Assert.ThrowsExactly<InvalidOperationException>(() => services.Authorize(url));
    }

    private static DefaultHttpContext Context(string? body = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("synthetic.invalid");
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
        }
        return context;
    }

    private sealed class PolicyFile : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("synthetic-policy-");
        internal PolicyFile(string content)
        {
            Path = System.IO.Path.Combine(_directory.FullName, "policy.xml");
            File.WriteAllText(Path, content);
        }
        internal string Path { get; }
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
