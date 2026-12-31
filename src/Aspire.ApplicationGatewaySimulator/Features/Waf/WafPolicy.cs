using Aspire.ApplicationGatewaySimulator.Features.Configuration;

namespace Aspire.ApplicationGatewaySimulator.Features.Waf;

internal sealed class WafPolicy
{
    private readonly WafDefinition _definition;
    private readonly Rule[] _rules;

    internal WafPolicy(WafDefinition definition, TimeProvider time)
    {
        _definition = definition;
        ConfigurationValidation.Require(Enum.IsDefined(definition.Mode) && definition.CustomRules.Length <= 100 &&
            definition.CustomRules.Count(rule => rule.RuleType == WafRuleType.RateLimitRule) <= 10 &&
            definition.CustomRules.Select(rule => rule.Priority).Distinct().Count() == definition.CustomRules.Length &&
            definition.CustomRules.Select(rule => rule.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == definition.CustomRules.Length,
            "Invalid WAF policy or duplicate rule priority/name.");
        _rules = definition.CustomRules.OrderBy(rule => rule.Priority).Select(rule =>
        {
            ConfigurationValidation.Require(rule.Name.Length is > 0 and <= 100 &&
                rule.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
                rule.Priority is >= 1 and <= 100 && Enum.IsDefined(rule.RuleType) &&
                Enum.IsDefined(rule.Action) && Enum.IsDefined(rule.State) && rule.MatchConditions.Length is > 0 and <= 16,
                "Invalid WAF custom rule.");
            var rate = rule.RuleType == WafRuleType.RateLimitRule;
            ConfigurationValidation.Require(rate ? rule.Action != WafAction.Allow &&
                rule.RateLimitThreshold is >= 1 and <= 1000 && rule.RateLimitDurationMinutes is 1 or 5 &&
                rule.GroupBy is { } group && Enum.IsDefined(group) :
                rule.RateLimitThreshold is null && rule.RateLimitDurationMinutes is null && rule.GroupBy is null,
                "Invalid or unsupported WAF rate limit configuration.");
            return new Rule(rule, rule.MatchConditions.Select(condition => new WafCondition(condition)).ToArray(),
                rate ? new WafRateLimit(rule.RateLimitThreshold!.Value, TimeSpan.FromMinutes(rule.RateLimitDurationMinutes!.Value), time) : null);
        }).ToArray();
    }

    // Only metadata is published. Match input (headers, cookies, URI/query values)
    // is never attached to a WAF diagnostic record.
    internal bool Blocks(HttpContext context, Action<WafCustomRule, string> report)
    {
        if (!_definition.Enabled) return false;
        foreach (var rule in _rules)
        {
            var definition = rule.Definition;
            if (definition.State == WafRuleState.Disabled || !rule.Conditions.All(condition => condition.Matches(context)))
                continue;
            if (rule.RateLimit is { } limiter && !limiter.Exceeded(definition.GroupBy == WafGroupBy.None ? "*" :
                context.Connection.RemoteIpAddress is { } address ? WafCondition.Normalize(address).ToString() : "unknown"))
                continue;
            var detection = _definition.Mode == WafMode.Detection;
            report(definition, detection ? "Detected" : definition.Action.ToString());
            if (definition.Action == WafAction.Log) continue;
            return !detection && definition.Action == WafAction.Block;
        }
        return false;
    }

    private sealed record Rule(WafCustomRule Definition, WafCondition[] Conditions, WafRateLimit? RateLimit);
}
