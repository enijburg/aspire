using Aspire.ApplicationGatewaySimulator.Features.Configuration;

namespace Aspire.ApplicationGatewaySimulator.Features.Routing;

internal sealed record Target(string? Pool, string? Settings, string? RewriteRuleSet, string? MatchedPattern,
    string? Redirect = null, int PathIndex = -1);

internal sealed class GatewayRouter(GatewayConfiguration configuration)
{
    internal KeyValuePair<string, RuleOptions>? FindListener(int port, string? host, ListenerProtocol protocol = ListenerProtocol.Https)
    {
        foreach (var rule in configuration.RoutingRules.OrderBy(pair => pair.Value.Priority))
        {
            var listener = configuration.Listeners[rule.Value.Listener];
            if (listener.Port == port && listener.Protocol == protocol && (listener.Hosts.Length == 0 ||
                listener.Hosts.Any(pattern => HostMatches(pattern, host ?? ""))))
                return rule;
        }
        return null;
    }

    internal static bool HostMatches(string pattern, string host)
    {
        if (pattern.StartsWith("*.", StringComparison.Ordinal))
            return host.Length > pattern.Length - 1 &&
                host.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase);
        return string.Equals(pattern, host, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool PathMatches(string pattern, string path) =>
        pattern.EndsWith('*') ? path.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase) :
            path.Equals(pattern, StringComparison.OrdinalIgnoreCase);

    internal static Target? FindTarget(RuleOptions rule, string path)
    {
        for (var index = 0; index < rule.Paths.Length; index++)
        {
            var pathRule = rule.Paths[index];
            var pattern = pathRule.Patterns.FirstOrDefault(value => PathMatches(value, path));
            if (pattern is not null)
                return new(pathRule.Pool, pathRule.Settings, pathRule.Redirect is null ? pathRule.RewriteRuleSet ?? rule.RewriteRuleSet : null, pattern, pathRule.Redirect, index);
        }
        return rule.Redirect is not null ? new(null, null, null, null, rule.Redirect) :
            rule.Pool is not null && rule.Settings is not null ?
                new(rule.Pool, rule.Settings, rule.RewriteRuleSet, null) : null;
    }
}
