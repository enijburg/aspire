using System.Text.Json.Serialization;

namespace Aspire.ApplicationGatewaySimulator.Features.Waf;

// An explicitly limited, Azure-shaped custom policy definition. Unknown JSON
// members and unsupported enum values are rejected by the shared serializer.
internal enum WafDecision { Allowed, Blocked, RequestTooLarge }
internal enum WafMode { Detection, Prevention }
internal enum WafAction { Allow, Block, Log }
internal enum WafRuleType { MatchRule, RateLimitRule }
internal enum WafRuleState { Enabled, Disabled }
internal enum WafVariable { RemoteAddr, RequestMethod, RequestUri, QueryString, RequestHeaders, RequestCookies, RequestBody, PostArgs }
internal enum WafOperator { Equal, Any, Contains, BeginsWith, EndsWith, Regex, IPMatch }
internal enum WafTransform { Lowercase, Uppercase, Trim, UrlDecode, UrlEncode, RemoveNulls, HtmlEntityDecode }
internal enum WafGroupBy { ClientAddr, None }

internal sealed class WafDefinition
{
    public bool Enabled { get; set; } = true;
    public WafMode Mode { get; set; } = WafMode.Detection;
    public bool RequestBodyCheck { get; set; } = true;
    public bool RequestBodyEnforcement { get; set; } = true;
    public int MaxRequestBodySizeInKb { get; set; } = 128;
    public int RequestBodyInspectionLimitInKb { get; set; } = 128;
    public WafCustomRule[] CustomRules { get; set; } = [];
}

internal sealed class WafCustomRule
{
    [JsonRequired]
    public string Name { get; set; } = "";
    [JsonRequired]
    public int Priority { get; set; }
    [JsonRequired]
    public WafRuleType RuleType { get; set; }
    public WafRuleState State { get; set; }
    [JsonRequired]
    public WafAction Action { get; set; }
    [JsonRequired]
    public WafMatchCondition[] MatchConditions { get; set; } = [];
    public int? RateLimitThreshold { get; set; }
    public int? RateLimitDurationMinutes { get; set; }
    public WafGroupBy? GroupBy { get; set; }
}

internal sealed class WafMatchCondition
{
    [JsonRequired]
    public WafMatchVariable[] MatchVariables { get; set; } = [];
    [JsonRequired]
    public WafOperator Operator { get; set; }
    public string[] MatchValues { get; set; } = [];
    public bool NegationCondition { get; set; }
    public WafTransform[] Transforms { get; set; } = [];
}

internal sealed class WafMatchVariable
{
    [JsonRequired]
    public WafVariable VariableName { get; set; }
    public string? Selector { get; set; }
}
