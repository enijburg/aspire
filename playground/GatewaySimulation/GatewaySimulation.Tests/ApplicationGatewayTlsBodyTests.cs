using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.TlsPolicies;
using Aspire.ApplicationGatewaySimulator.Features.Waf;
using Microsoft.AspNetCore.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class ApplicationGatewayTlsBodyTests
{
    [TestMethod]
    public void ModernPoliciesHaveDistinctCipherSetsAndListenerOverrides()
    {
        var modern = TlsPolicyRegistry.Compile(new() { PolicyName = "AppGwSslPolicy20220101" });
        var strict = TlsPolicyRegistry.Compile(new() { PolicyName = "AppGwSslPolicy20220101S" });
        Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13, modern.Protocols);
        Assert.HasCount(10, modern.Ciphers);
        Assert.HasCount(6, strict.Ciphers);
        Assert.IsTrue(modern.Ciphers.Contains(TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA256));
        Assert.IsFalse(strict.Ciphers.Contains(TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA256));
        var config = new GatewayConfiguration { TlsPolicy = "strict" };
        config.TlsPolicies["strict"] = new() { PolicyName = "AppGwSslPolicy20220101S" };
        config.TlsPolicies["tls13"] = new() { PolicyType = TlsPolicyType.CustomV2, MinimumProtocolVersion = "1.3" };
        config.Listeners["first"] = new();
        config.Listeners["second"] = new() { TlsPolicy = "tls13" };
        var registry = new TlsPolicyRegistry(config);
        Assert.AreEqual(6, registry.Resolve(config.Listeners["first"]).Ciphers.Length);
        Assert.AreEqual(SslProtocols.Tls13, registry.Resolve(config.Listeners["second"]).Protocols);
        config.Listeners["second"].Protocol = ListenerProtocol.Http;
        Assert.ThrowsExactly<InvalidOperationException>(() => new TlsPolicyRegistry(config));
    }

    [TestMethod]
    public void CustomPoliciesRejectLegacyUnknownAndConflictingSettings()
    {
        var definition = new TlsPolicyDefinition { PolicyType = TlsPolicyType.CustomV2, MinimumProtocolVersion = "1.2",
            CipherSuites = ["TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256"] };
        Assert.HasCount(3, TlsPolicyRegistry.Compile(definition).Ciphers);
        definition.CipherSuites = ["TLS_RSA_WITH_3DES_EDE_CBC_SHA"];
        Assert.ThrowsExactly<InvalidOperationException>(() => TlsPolicyRegistry.Compile(definition));
        definition.MinimumProtocolVersion = "1.3";
        Assert.ThrowsExactly<InvalidOperationException>(() => TlsPolicyRegistry.Compile(definition));
        definition.CipherSuites = [];
        Assert.HasCount(2, TlsPolicyRegistry.Compile(definition).Ciphers);
        definition.MinimumProtocolVersion = "1.1";
        Assert.ThrowsExactly<InvalidOperationException>(() => TlsPolicyRegistry.Compile(definition));
        Assert.ThrowsExactly<InvalidOperationException>(() => TlsPolicyRegistry.Compile(new() { PolicyName = "AppGwSslPolicy20150501" }));
    }

    [TestMethod]
    public async Task BoundedInspectionReplaysCompleteChunkedBodyAndSkipsPartialJson()
    {
        var definition = new WafDefinition { RequestBodyEnforcement = false, RequestBodyInspectionLimitInKb = 1 };
        var payload = "marker=synthetic%2Bvalue&payload=" + new string('x', 1600);
        var context = Request(payload, "application/x-www-form-urlencoded", knownLength: false);
        var reader = new WafBodyReader(context, definition);
        var body = await reader.InspectAsync();
        Assert.IsTrue(new WafCondition(Condition(WafVariable.PostArgs, "marker", "synthetic+value")).Matches(context, body));
        Assert.IsFalse(new WafCondition(Condition(WafVariable.PostArgs, "payload", new string('x', 100))).Matches(context, body));
        using var replayed = new StreamReader(context.Request.Body);
        Assert.AreEqual(payload, await replayed.ReadToEndAsync());

        var json = Request("{\"marker\":\"synthetic\",\"payload\":\"" + new string('x', 1600) + "\"}", "application/json");
        var snapshot = await new WafBodyReader(json, definition).InspectAsync();
        Assert.IsFalse(snapshot.Supports(WafVariable.PostArgs));
    }

    [TestMethod]
    public async Task DetectionDoesNotBlockSizeAndDisabledInspectionDoesNotMatchNegation()
    {
        var context = Request("marker=synthetic&payload=" + new string('x', 1500), "application/x-www-form-urlencoded", knownLength: false);
        var definition = new WafDefinition { Mode = WafMode.Detection, MaxRequestBodySizeInKb = 1, RequestBodyInspectionLimitInKb = 1 };
        var hits = new List<string>();
        Assert.AreEqual(WafDecision.Allowed, await new WafPolicy(definition, TimeProvider.System).EvaluateAsync(context,
            (rule, _, action) => hits.Add(rule + ":" + action)));
        CollectionAssert.AreEqual(new[] { "RequestBodySize:Detected" }, hits);
        var rule = new WafCustomRule
        {
            Name = "synthetic-negated", Priority = 1, Action = WafAction.Block,
            MatchConditions = [Condition(WafVariable.PostArgs, "marker", "synthetic")]
        };
        rule.MatchConditions[0].NegationCondition = true;
        definition.Mode = WafMode.Prevention;
        definition.RequestBodyCheck = false;
        definition.CustomRules = [rule];
        Assert.AreEqual(WafDecision.Allowed, await new WafPolicy(definition, TimeProvider.System).EvaluateAsync(
            Request("marker=other", "application/x-www-form-urlencoded"), (_, _, _) => { }));
        Assert.AreEqual(WafDecision.RequestTooLarge, await new WafPolicy(definition, TimeProvider.System).EvaluateAsync(
            Request(new string('x', 1500), "application/json"), (_, _, _) => { }));
    }

    [TestMethod]
    public async Task StructuredBodyMatchingSupportsJsonScalarsAndRawXmlWithoutParsingEntities()
    {
        var definition = new WafDefinition();
        var context = Request("""{"marker":"synthetic-arg","enabled":true}""", "application/json");
        var snapshot = await new WafBodyReader(context, definition).InspectAsync();
        Assert.IsTrue(new WafCondition(Condition(WafVariable.PostArgs, "marker", "synthetic-arg")).Matches(context, snapshot));
        Assert.IsTrue(new WafCondition(Condition(WafVariable.PostArgs, "enabled", "true")).Matches(context, snapshot));
        Assert.IsFalse(snapshot.Supports(WafVariable.RequestBody));
        var xml = Request("<synthetic>value</synthetic>", "text/xml");
        var raw = await new WafBodyReader(xml, definition).InspectAsync();
        Assert.IsTrue(new WafCondition(Condition(WafVariable.RequestBody, null, "<synthetic>value</synthetic>")).Matches(xml, raw));
        Assert.IsFalse(raw.Supports(WafVariable.PostArgs));
    }

    private static DefaultHttpContext Request(string payload, string contentType, bool knownLength = true)
    {
        var context = new DefaultHttpContext();
        var bytes = Encoding.UTF8.GetBytes(payload);
        context.Request.Method = "POST";
        context.Request.ContentType = contentType;
        context.Request.Body = new MemoryStream(bytes);
        if (knownLength) context.Request.ContentLength = bytes.Length;
        return context;
    }

    private static WafMatchCondition Condition(WafVariable variable, string? selector, string value) =>
        new() { MatchVariables = [new() { VariableName = variable, Selector = selector }], Operator = WafOperator.Equal, MatchValues = [value] };
}
