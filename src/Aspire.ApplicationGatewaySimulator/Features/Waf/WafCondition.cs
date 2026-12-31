using System.Net;
using System.Text.RegularExpressions;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.GatewaySimulators;

namespace Aspire.ApplicationGatewaySimulator.Features.Waf;

internal sealed class WafCondition
{
    private readonly WafMatchCondition _condition;
    private readonly Regex[] _patterns;
    private readonly IPNetwork[] _networks;

    internal WafCondition(WafMatchCondition condition)
    {
        _condition = condition;
        ConfigurationValidation.Require(condition.MatchVariables.Length is > 0 and <= 16 &&
            condition.MatchValues.Length <= 32 && condition.Transforms.Length <= 8 &&
            Enum.IsDefined(condition.Operator) && condition.Transforms.All(transform => Enum.IsDefined(transform)),
            "Invalid WAF match condition.");
        ConfigurationValidation.Require(condition.Operator == WafOperator.Any ? condition.MatchValues.Length == 0 :
            condition.MatchValues.Length > 0 && condition.MatchValues.All(value => value is not null && value.Length <= 1024),
            "Invalid WAF match values.");
        foreach (var variable in condition.MatchVariables)
        {
            ConfigurationValidation.Require(Enum.IsDefined(variable.VariableName), "Unsupported WAF match variable.");
            ConfigurationValidation.Require(variable.VariableName is WafVariable.RequestHeaders or WafVariable.RequestCookies or WafVariable.PostArgs ?
                variable.Selector is { Length: > 0 and <= 128 } && SyntheticKey.IsHeaderName(variable.Selector) :
                variable.Selector is null, "Invalid WAF selector.");
            ConfigurationValidation.Require((condition.Operator == WafOperator.IPMatch) == (variable.VariableName == WafVariable.RemoteAddr),
                "IPMatch requires RemoteAddr and RemoteAddr requires IPMatch.");
        }
        ConfigurationValidation.Require(condition.Operator != WafOperator.IPMatch || condition.Transforms.Length == 0,
            "IPMatch does not support transforms.");
        _patterns = condition.Operator == WafOperator.Regex ? condition.MatchValues.Select(value =>
            new Regex(value, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))).ToArray() : [];
        _networks = condition.Operator == WafOperator.IPMatch ? condition.MatchValues.Select(ParseNetwork).ToArray() : [];
    }

    internal bool RequiresBody => _condition.MatchVariables.Any(variable => IsBody(variable.VariableName));

    internal bool Matches(HttpContext context, WafBodySnapshot? body = null) => _condition.MatchVariables.Any(variable =>
        IsBody(variable.VariableName) ?
            body is not null && body.Supports(variable.VariableName) &&
                (body.Values(variable).Any(MatchesValue) != _condition.NegationCondition) :
            Values(context, variable).Any(MatchesValue) != _condition.NegationCondition);

    private static bool IsBody(WafVariable variable) => variable is WafVariable.RequestBody or WafVariable.PostArgs;

    private bool MatchesValue(string raw)
    {
        var value = raw;
        foreach (var transform in _condition.Transforms)
            value = transform switch
            {
                WafTransform.Lowercase => value.ToLowerInvariant(),
                WafTransform.Uppercase => value.ToUpperInvariant(),
                WafTransform.Trim => value.Trim(),
                WafTransform.UrlDecode => WebUtility.UrlDecode(value),
                WafTransform.UrlEncode => WebUtility.UrlEncode(value),
                WafTransform.RemoveNulls => value.Replace("\0", "", StringComparison.Ordinal),
                WafTransform.HtmlEntityDecode => WebUtility.HtmlDecode(value),
                _ => throw new InvalidOperationException("Unsupported WAF transform.")
            };
        return _condition.Operator switch
        {
            WafOperator.Any => true,
            WafOperator.Equal => _condition.MatchValues.Contains(value, StringComparer.Ordinal),
            WafOperator.Contains => _condition.MatchValues.Any(match => value.Contains(match, StringComparison.Ordinal)),
            WafOperator.BeginsWith => _condition.MatchValues.Any(match => value.StartsWith(match, StringComparison.Ordinal)),
            WafOperator.EndsWith => _condition.MatchValues.Any(match => value.EndsWith(match, StringComparison.Ordinal)),
            WafOperator.Regex => _patterns.Any(pattern => pattern.IsMatch(value)),
            WafOperator.IPMatch => IPAddress.TryParse(value, out var address) && _networks.Any(network => network.Contains(address)),
            _ => throw new InvalidOperationException("Unsupported WAF operator.")
        };
    }

    private static IEnumerable<string> Values(HttpContext context, WafMatchVariable variable)
    {
        switch (variable.VariableName)
        {
            case WafVariable.RemoteAddr:
                if (context.Connection.RemoteIpAddress is { } address)
                    yield return Normalize(address).ToString();
                break;
            case WafVariable.RequestMethod:
                yield return context.Request.Method;
                break;
            case WafVariable.RequestUri:
                yield return context.Request.PathBase.ToUriComponent() + context.Request.Path.ToUriComponent() +
                    context.Request.QueryString.ToUriComponent();
                break;
            case WafVariable.QueryString:
                yield return context.Request.QueryString.Value?.TrimStart('?') ?? "";
                break;
            case WafVariable.RequestHeaders:
                foreach (var value in context.Request.Headers[variable.Selector!])
                    if (value is not null) yield return value;
                break;
            case WafVariable.RequestCookies:
                if (context.Request.Cookies.TryGetValue(variable.Selector!, out var cookie))
                    yield return cookie;
                break;
        }
    }

    internal static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IPNetwork ParseNetwork(string value)
    {
        if (IPNetwork.TryParse(value, out var network)) return network;
        if (IPAddress.TryParse(value, out var address))
        {
            address = Normalize(address);
            return new IPNetwork(address, address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
        }
        throw new InvalidOperationException("Invalid WAF IP address or CIDR.");
    }
}
