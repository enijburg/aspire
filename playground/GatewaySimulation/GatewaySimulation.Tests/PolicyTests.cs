using System.Text;
using Aspire.ApiManagementSimulator;
using Microsoft.AspNetCore.Http;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class PolicyTests
{
    [TestMethod]
    public async Task LiteralPolicies_ExecuteInOrder()
    {
        using var directory = new TemporaryPolicy("""
            <policies><inbound>
              <set-header name="X-Test" exists-action="override"><value>expected</value></set-header>
              <check-header name="X-Test"><value>expected</value></check-header>
              <rewrite-uri template="/changed" copy-unmatched-params="false" />
            </inbound></policies>
            """);
        var policy = InboundPolicy.Load(directory.Path, "X-Synthetic-Key");
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Test"] = "old";
        context.Request.QueryString = new QueryString("?x=1");
        Assert.IsTrue(await policy.ApplyAsync(context));
        Assert.AreEqual("expected", context.Request.Headers["X-Test"].ToString());
        Assert.AreEqual("/changed", context.Request.Path.Value);
        Assert.IsFalse(context.Request.QueryString.HasValue);
    }

    [TestMethod]
    public async Task TrustedHeaderMapping_ReplacesAllSuppliedDestinationValues()
    {
        using var directory = new TemporaryPolicy("""
            <policies><inbound>
              <set-header name="X-Backend-Identity" exists-action="override">
                <value>@(context.Request.Headers.GetValueOrDefault("x-Trusted-Identity", ""))</value>
              </set-header>
              <check-header name="X-Backend-Identity"><value>synthetic-alpha</value></check-header>
            </inbound></policies>
            """);
        var policy = InboundPolicy.Load(directory.Path, "X-Trusted-Identity");
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Trusted-Identity"] = "synthetic-alpha";
        context.Request.Headers["X-Backend-Identity"] = new[] { "injected", "duplicate" };
        Assert.IsTrue(await policy.ApplyAsync(context));
        Assert.AreEqual(1, context.Request.Headers["X-Backend-Identity"].Count);
        Assert.AreEqual("synthetic-alpha", context.Request.Headers["X-Backend-Identity"].ToString());
        Assert.AreEqual("synthetic-alpha", context.Request.Headers["X-Trusted-Identity"].ToString());
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("empty")]
    [DataRow("malformed")]
    [DataRow("duplicate")]
    public async Task TrustedHeaderMapping_FailsClosedForInvalidSource(string scenario)
    {
        using var directory = new TemporaryPolicy("""
            <policies><inbound>
              <set-header name="X-Backend-Identity" exists-action="override">
                <value>@(context.Request.Headers.GetValueOrDefault("X-Synthetic-Key", ""))</value>
              </set-header>
            </inbound></policies>
            """);
        var policy = InboundPolicy.Load(directory.Path, "X-Synthetic-Key");
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Backend-Identity"] = "injected";
        switch (scenario)
        {
            case "empty":
                context.Request.Headers["X-Synthetic-Key"] = "";
                break;
            case "malformed":
                context.Request.Headers["X-Synthetic-Key"] = "invalid key";
                break;
            case "duplicate":
                context.Request.Headers["X-Synthetic-Key"] = new[] { "one", "two" };
                break;
        }
        Assert.IsFalse(await policy.ApplyAsync(context));
        Assert.AreEqual(403, context.Response.StatusCode);
        Assert.IsFalse(context.Request.Headers.ContainsKey("X-Backend-Identity"));
    }

    [TestMethod]
    public void TrustedHeaderMapping_RequiresConfiguredTrustedSource()
    {
        using var directory = new TemporaryPolicy("""
            <policies><inbound>
              <set-header name="X-Backend-Identity" exists-action="override">
                <value>@(context.Request.Headers.GetValueOrDefault("X-Synthetic-Key", ""))</value>
              </set-header>
            </inbound></policies>
            """);
        Assert.ThrowsExactly<InvalidOperationException>(() => InboundPolicy.Load(directory.Path, null));
    }

    [TestMethod]
    public async Task ReturnResponse_StopsForwarding()
    {
        using var directory = new TemporaryPolicy("""
            <policies><inbound>
              <return-response><set-status code="429"/><set-body>limited</set-body></return-response>
            </inbound></policies>
            """);
        var policy = InboundPolicy.Load(directory.Path, "X-Synthetic-Key");
        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        Assert.IsFalse(await policy.ApplyAsync(context));
        Assert.AreEqual(429, context.Response.StatusCode);
        Assert.AreEqual("limited", Encoding.UTF8.GetString(body.ToArray()));
    }

    [TestMethod]
    [DataRow("<policies><inbound><choose /></inbound></policies>")]
    [DataRow("<policies><outbound><set-header name='X-Test' exists-action='delete'/></outbound></policies>")]
    [DataRow("<policies><inbound><set-header name='x-synthetic-key' exists-action='override'><value>spoof</value></set-header></inbound></policies>")]
    [DataRow("<policies><inbound><rewrite-uri template='@(&quot;/other&quot;)' /></inbound></policies>")]
    [DataRow("<policies><inbound><check-header name='X-Test' failed-check-httpcode='wrong'/></inbound></policies>")]
    [DataRow("<policies><inbound><set-header name='X-Backend' exists-action='override'><value>@(context.Request.Headers.GetValueOrDefault(&quot;X-Spoof&quot;, &quot;&quot;))</value></set-header></inbound></policies>")]
    [DataRow("<policies><inbound><set-header name='X-Backend' exists-action='append'><value>@(context.Request.Headers.GetValueOrDefault(&quot;X-Synthetic-Key&quot;, &quot;&quot;))</value></set-header></inbound></policies>")]
    [DataRow("<policies><inbound><set-header name='X-Backend' exists-action='override'><value>@(context.Request.Headers.GetValueOrDefault(&quot;X-Synthetic-Key&quot;, &quot;&quot;))</value><value>literal</value></set-header></inbound></policies>")]
    [DataRow("<policies><inbound><set-header name='Host' exists-action='override'><value>@(context.Request.Headers.GetValueOrDefault(&quot;X-Synthetic-Key&quot;, &quot;&quot;))</value></set-header></inbound></policies>")]
    [DataRow("<policies><inbound><set-header name='X-Backend' exists-action='override'><value>@(1 + 1)</value></set-header></inbound></policies>")]
    public void UnsupportedOrUnsafePolicy_FailsAtStartup(string xml)
    {
        using var directory = new TemporaryPolicy(xml);
        Assert.ThrowsExactly<InvalidOperationException>(() => InboundPolicy.Load(directory.Path, "X-Synthetic-Key"));
    }

    private sealed class TemporaryPolicy : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gateway-policy-");

        public TemporaryPolicy(string content)
        {
            Path = System.IO.Path.Combine(_directory.FullName, "policy.xml");
            File.WriteAllText(Path, content);
        }

        public string Path { get; }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
