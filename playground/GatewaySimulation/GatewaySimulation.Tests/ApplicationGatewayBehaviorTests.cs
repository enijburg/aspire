using Aspire.ApplicationGatewaySimulator.Features.BackendSettings;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.ForwardedHeaders;
using Aspire.ApplicationGatewaySimulator.Features.HealthProbes;
using Aspire.ApplicationGatewaySimulator.Features.Listeners;
using Aspire.ApplicationGatewaySimulator.Features.RewriteRules;
using Aspire.ApplicationGatewaySimulator.Features.Routing;
using Aspire.GatewaySimulators;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class ApplicationGatewayBehaviorTests
{
    [TestMethod]
    public void PathRulesAreOrderedCaseInsensitiveAndIgnoreQuery()
    {
        var rule = new RuleOptions
        {
            Pool = "default", Settings = "settings",
            Paths =
            [
                new() { Patterns = ["/synthetic*"], Pool = "first", Settings = "settings" },
                new() { Patterns = ["/synthetic/exact"], Pool = "second", Settings = "settings" }
            ]
        };
        Assert.AreEqual("first", GatewayRouter.FindTarget(rule, "/SYNTHETIC/exact")!.Pool);
        Assert.AreEqual("default", GatewayRouter.FindTarget(rule, "/other")!.Pool);
        Assert.IsTrue(GatewayRouter.HostMatches("*.synthetic.test", "a.synthetic.test"));
        Assert.IsFalse(GatewayRouter.HostMatches("*.synthetic.test", "synthetic.test"));
        Assert.IsFalse(GatewayRouter.HostMatches("*.synthetic.test", "a.synthetic.test.invalid"));
    }

    [TestMethod]
    public void ListenerPriorityPrecedesHostSpecificity()
    {
        var config = new GatewayConfiguration();
        config.Listeners["basic"] = new();
        config.Listeners["specific"] = new() { Hosts = ["strict.synthetic.test"] };
        config.RoutingRules["basic"] = new() { Listener = "basic", Priority = 20 };
        config.RoutingRules["specific"] = new() { Listener = "specific", Priority = 10 };
        var router = new GatewayRouter(config);
        Assert.AreEqual("specific", router.FindListener(8443, "strict.synthetic.test")!.Value.Key);
        Assert.AreEqual("basic", router.FindListener(8443, "other.synthetic.test")!.Value.Key);
        Assert.IsNull(router.FindListener(8444, "strict.synthetic.test"));
    }

    [TestMethod]
    public void BackendSettingsAndProbeStatePreserveIndependentSemantics()
    {
        var destination = new Uri("https://synthetic-backend.test/");
        Assert.AreEqual("original.synthetic.test", BackendTransport.SelectHost(new(), destination, "original.synthetic.test"));
        Assert.AreEqual("synthetic-backend.test", BackendTransport.SelectHost(new() { HostSelection = HostSelection.BackendAddress }, destination, "original.synthetic.test"));
        Assert.AreEqual("/target/one", BackendTransport.OverridePath("/route/one", "/route/*", "/target/"));
        Assert.AreEqual("/target/route/one", BackendTransport.OverridePath("/route/one", null, "/target/"));

        var health = new ProbeHealth(3);
        Assert.IsFalse(health.Healthy);
        health.Record(true);
        Assert.IsTrue(health.Healthy);
        health.Record(false);
        health.Record(false);
        Assert.IsTrue(health.Healthy);
        health.Record(false);
        Assert.IsFalse(health.Healthy);
        health.Record(true);
        Assert.IsTrue(health.Healthy);
        Assert.AreEqual((200, 399), ProbeHealth.ParseStatusCodes("200-399,403")[0]);
        Assert.ThrowsExactly<InvalidOperationException>(() => ProbeHealth.ParseStatusCodes("399-200"));
    }

    [TestMethod]
    public void AzureHeadersReplaceSpoofedValuesAndPreserveOriginalUrl()
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("strict.synthetic.test:8443");
        context.Request.Path = "/synthetic";
        context.Request.QueryString = new QueryString("?x=1");
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        context.Connection.RemotePort = 12345;
        context.Request.Headers["X-Original-Host"] = "spoof";
        context.Request.Headers["X-Forwarded-For"] = "spoof";
        context.Request.Headers["X-Forwarded-Host"] = "spoof";
        AzureHeaders.Apply(context, OriginalRequest.Capture(context));
        Assert.AreEqual("strict.synthetic.test:8443", context.Request.Headers["X-Original-Host"].ToString());
        Assert.AreEqual("/synthetic?x=1", context.Request.Headers["X-Original-URL"].ToString());
        Assert.AreEqual("127.0.0.1:12345", context.Request.Headers["X-Forwarded-For"].ToString());
        Assert.IsFalse(context.Request.Headers.ContainsKey("X-Forwarded-Host"));
    }

    [TestMethod]
    public void RewriteCapturesConditionAndUpdatesPathQueryAndResponse()
    {
        var rewrite = RewriteRuleSet.Compile(new()
        {
            Rules =
            [
                new() { Sequence = 1, Conditions = [new() { Variable = "var_uri_path", Pattern = "^/synthetic/([a-z]+)$" }],
                    Path = "/rewritten/{var_uri_path_1}", Query = "test=1", ReevaluatePathMap = true,
                    RequestHeaders = new() { ["X-Synthetic-Value"] = "{var_uri_path_1}" } },
                new() { Sequence = 2, ResponseHeaders = new() { ["X-Synthetic-Response"] = "changed" } }
            ]
        }, null);
        var context = new DefaultHttpContext();
        context.Request.Path = "/synthetic/example";
        var original = OriginalRequest.Capture(context);
        var state = new ConnectionState("listener", ClientAuthentication.Passthrough);
        Assert.IsTrue(rewrite.ApplyRequest(context, original, state, null));
        Assert.AreEqual("/rewritten/example", context.Request.Path.Value);
        Assert.AreEqual("?test=1", context.Request.QueryString.Value);
        Assert.AreEqual("example", context.Request.Headers["X-Synthetic-Value"].ToString());
        rewrite.ApplyResponse(context, original, state, null);
        Assert.AreEqual("changed", context.Response.Headers["X-Synthetic-Response"].ToString());
    }

    [TestMethod]
    public void CompatibilityRejectsBackendMutualTlsButLegacyRemainsExplicit()
    {
        var values = new Dictionary<string, string?>
        {
            ["Gateway:ApplicationGateway:AzureCompatibility"] = "true"
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var legacy = new GatewayOptions { BackendAddress = "https://synthetic-backend.test",
            ServerCertificate = "server.pem", ServerKey = "server.key",
            BackendClientCertificate = "client.pem", BackendClientKey = "client.key" };
        var topology = GatewayConfiguration.Load(config, legacy);
        Assert.ThrowsExactly<InvalidOperationException>(() => ConfigurationValidation.Validate(topology, legacy, new Dictionary<string, RewriteRuleSet>()));
        topology.AzureCompatibility = false;
        ConfigurationValidation.Validate(topology, legacy, new Dictionary<string, RewriteRuleSet>());
        Assert.AreEqual(20, topology.BackendSettings["default"].TimeoutSeconds);
    }
}
