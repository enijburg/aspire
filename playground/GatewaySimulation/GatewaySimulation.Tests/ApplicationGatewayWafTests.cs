using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.Diagnostics;
using Aspire.ApplicationGatewaySimulator.Features.Routing;
using Aspire.ApplicationGatewaySimulator.Features.Waf;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.Json;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class ApplicationGatewayWafTests
{
    [TestMethod]
    public void ConditionsCombineValuesVariablesTransformsAndNegation()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Synthetic-First"] = new[] { "other", " SYNTHETIC%2DVALUE " };
        context.Request.Headers["X-Synthetic-Second"] = "synthetic-other";
        var condition = new WafMatchCondition
        {
            MatchVariables =
            [
                new() { VariableName = WafVariable.RequestHeaders, Selector = "X-Synthetic-First" },
                new() { VariableName = WafVariable.RequestHeaders, Selector = "X-Synthetic-Second" }
            ],
            Operator = WafOperator.Equal,
            MatchValues = ["synthetic-value", "synthetic-alternate"],
            Transforms = [WafTransform.Trim, WafTransform.UrlDecode, WafTransform.Lowercase]
        };
        Assert.IsTrue(new WafCondition(condition).Matches(context));
        condition.NegationCondition = true;
        Assert.IsTrue(new WafCondition(condition).Matches(context)); // second variable does not match
        condition.MatchVariables = [condition.MatchVariables[0]];
        Assert.IsFalse(new WafCondition(condition).Matches(context));
        context.Request.Headers.Remove("X-Synthetic-First");
        Assert.IsTrue(new WafCondition(condition).Matches(context));
    }

    [TestMethod]
    public void RemoteAddressUsesSocketNotForwardedHeader()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:192.0.2.10");
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.10";
        var condition = new WafMatchCondition
        {
            MatchVariables = [new() { VariableName = WafVariable.RemoteAddr }],
            Operator = WafOperator.IPMatch,
            MatchValues = ["192.0.2.0/24", "2001:db8::/32"]
        };
        Assert.IsTrue(new WafCondition(condition).Matches(context));
        context.Connection.RemoteIpAddress = IPAddress.Parse("2001:db8::10");
        Assert.IsTrue(new WafCondition(condition).Matches(context));
        context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.10");
        Assert.IsFalse(new WafCondition(condition).Matches(context));
        condition.MatchVariables = [new() { VariableName = WafVariable.RequestHeaders, Selector = "X-Forwarded-For" }];
        Assert.ThrowsExactly<InvalidOperationException>(() => new WafCondition(condition));
    }

    [TestMethod]
    public async Task PreventionTerminatesOnAllowOrBlockAndDetectionReportsWithoutBlocking()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/synthetic";
        var log = Match("log", 1, WafAction.Log);
        var disabled = Match("disabled", 2, WafAction.Block);
        disabled.State = WafRuleState.Disabled;
        var allow = Match("allow", 3, WafAction.Allow);
        var block = Match("block", 4, WafAction.Block);
        var definition = new WafDefinition { Mode = WafMode.Prevention, CustomRules = [block, disabled, allow, log] };
        var hits = new List<string>();
        Assert.AreEqual(WafDecision.Allowed, await new WafPolicy(definition, TimeProvider.System).EvaluateAsync(context, (rule, _, action) => hits.Add(rule + ":" + action)));
        CollectionAssert.AreEqual(new[] { "log:Log", "allow:Allow" }, hits);
        allow.State = WafRuleState.Disabled;
        hits.Clear();
        Assert.AreEqual(WafDecision.Blocked, await new WafPolicy(definition, TimeProvider.System).EvaluateAsync(context, (rule, _, action) => hits.Add(rule + ":" + action)));
        CollectionAssert.AreEqual(new[] { "log:Log", "block:Block" }, hits);
        definition.Mode = WafMode.Detection;
        hits.Clear();
        Assert.AreEqual(WafDecision.Allowed, await new WafPolicy(definition, TimeProvider.System).EvaluateAsync(context, (rule, _, action) => hits.Add(rule + ":" + action)));
        CollectionAssert.AreEqual(new[] { "log:Detected", "block:Detected" }, hits);
        definition.Enabled = false;
        hits.Clear();
        Assert.AreEqual(WafDecision.Allowed, await new WafPolicy(definition, TimeProvider.System).EvaluateAsync(context, (rule, _, action) => hits.Add(rule + ":" + action)));
        Assert.AreEqual(0, hits.Count);
    }

    [TestMethod]
    public void RateLimitExpiresAndBoundsIndependentGroups()
    {
        var clock = new TestClock();
        var limiter = new WafRateLimit(2, TimeSpan.FromMinutes(1), clock);
        Assert.IsFalse(limiter.Exceeded("synthetic-a"));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.IsFalse(limiter.Exceeded("synthetic-a"));
        Assert.IsTrue(limiter.Exceeded("synthetic-a"));
        Assert.IsFalse(limiter.Exceeded("synthetic-b"));
        clock.Advance(TimeSpan.FromSeconds(50));
        Assert.IsFalse(limiter.Exceeded("synthetic-a"));
        Assert.IsTrue(limiter.Exceeded("synthetic-a"));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.IsFalse(limiter.Exceeded("synthetic-a"));

        var bounded = new WafRateLimit(1, TimeSpan.FromMinutes(1), clock);
        for (var index = 0; index < WafRateLimit.MaximumGroups; index++)
            Assert.IsFalse(bounded.Exceeded("synthetic-" + index));
        Assert.IsTrue(bounded.Exceeded("synthetic-overflow"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.IsFalse(bounded.Exceeded("synthetic-overflow"));
    }

    [TestMethod]
    public async Task PolicyAttachmentsHaveIndependentCountersAndRejectUnknownReferences()
    {
        var clock = new TestClock();
        var rate = Match("synthetic-rate", 1, WafAction.Block);
        rate.RuleType = WafRuleType.RateLimitRule;
        rate.RateLimitThreshold = 1;
        rate.RateLimitDurationMinutes = 1;
        rate.GroupBy = WafGroupBy.None;
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new WafDefinition { Mode = WafMode.Prevention, CustomRules = [rate] },
                GatewayConfiguration.JsonOptions));
            var config = new GatewayConfiguration { WafPolicy = "synthetic" };
            config.WafPolicyFiles["synthetic"] = path;
            config.Listeners["first"] = new();
            config.Listeners["second"] = new();
            config.RoutingRules["first"] = new()
            {
                Listener = "first", Pool = "synthetic", Settings = "synthetic",
                Paths = [new() { Patterns = ["/synthetic", "/synthetic-other"], Pool = "synthetic", Settings = "synthetic", WafPolicy = "synthetic" }]
            };
            config.RoutingRules["second"] = new() { Listener = "second", Pool = "synthetic", Settings = "synthetic" };
            var registry = new WafPolicyRegistry(config, clock);
            var context = new DefaultHttpContext();
            context.Request.Path = "/synthetic";
            var access = new GatewayAccessLog(context);
            Assert.AreEqual(WafDecision.Allowed, await registry.EvaluateAsync(context, "first", null, access, NullLogger.Instance));
            Assert.AreEqual(WafDecision.Blocked, await registry.EvaluateAsync(context, "first", null, access, NullLogger.Instance));
            Assert.AreEqual("synthetic", access.WafPolicyName);
            Assert.AreEqual("synthetic-rate", access.WafRuleName);
            Assert.AreEqual("Block", access.WafAction);
            Assert.AreEqual(WafDecision.Allowed, await registry.EvaluateAsync(context, "second", null, access, NullLogger.Instance));
            var target = GatewayRouter.FindTarget(config.RoutingRules["first"], "/synthetic");
            Assert.AreEqual(WafDecision.Allowed, await registry.EvaluateAsync(context, "first", target, access, NullLogger.Instance));
            var otherPattern = GatewayRouter.FindTarget(config.RoutingRules["first"], "/synthetic-other");
            Assert.AreEqual(WafDecision.Blocked, await registry.EvaluateAsync(context, "first", otherPattern, access, NullLogger.Instance));
            config.Listeners["first"].WafPolicy = "unknown";
            Assert.ThrowsExactly<InvalidOperationException>(() => new WafPolicyRegistry(config, clock));
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void InvalidOrUnsupportedRulesFailAtStartup()
    {
        var rule = Match("synthetic", 1, WafAction.Allow);
        rule.RuleType = WafRuleType.RateLimitRule;
        Assert.ThrowsExactly<InvalidOperationException>(() => new WafPolicy(new() { CustomRules = [rule] }, TimeProvider.System));
        rule.RuleType = WafRuleType.MatchRule;
        Assert.ThrowsExactly<InvalidOperationException>(() => new WafPolicy(new() { CustomRules = [rule, rule] }, TimeProvider.System));
        Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<WafDefinition>(
            """{"customRules":[{"name":"synthetic","priority":1,"ruleType":"MatchRule","matchConditions":[]}]}""",
            GatewayConfiguration.JsonOptions)); // absent action must not become Allow
        Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<WafDefinition>(
            """{"managedRules":{}}""", GatewayConfiguration.JsonOptions));
    }

    private static WafCustomRule Match(string name, int priority, WafAction action) => new()
    {
        Name = name, Priority = priority, Action = action,
        MatchConditions =
        [
            new()
            {
                MatchVariables = [new() { VariableName = WafVariable.RequestUri }],
                Operator = WafOperator.BeginsWith, MatchValues = ["/synthetic"]
            }
        ]
    };

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan amount) => _timestamp += amount.Ticks;
    }
}
