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
