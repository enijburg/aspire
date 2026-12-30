using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.Routing;

namespace Aspire.ApplicationGatewaySimulator.Features.Redirection;

internal static class GatewayRedirect
{
    internal static void Validate(RedirectOptions redirect, GatewayConfiguration configuration)
    {
        ConfigurationValidation.Require(redirect.StatusCode is 301 or 302 or 303 or 307 &&
            (redirect.TargetListener is null) != (redirect.TargetUrl is null),
            "A redirect requires one target and a supported 301, 302, 303 or 307 status.");
        if (redirect.TargetListener is { } listenerName)
        {
            ConfigurationValidation.Require(configuration.Listeners.ContainsKey(listenerName), "Unknown redirect listener.");
            ConfigurationValidation.Require(redirect.TargetHost is null || ConfigurationValidation.IsHost(redirect.TargetHost),
                "Invalid advertised redirect host.");
            ConfigurationValidation.Require(redirect.TargetPort is null or (> 0 and <= 65535), "Invalid advertised redirect port.");
            var listener = configuration.Listeners[listenerName];
            if (redirect.TargetHost is { } fixedHost && listener.Hosts.Length > 0)
                ConfigurationValidation.Require(listener.Hosts.Any(pattern => GatewayRouter.HostMatches(pattern, fixedHost)),
                    "Advertised redirect host is not accepted by the target listener.");
        }
        else
        {
            ConfigurationValidation.Require(redirect.TargetHost is null && redirect.TargetPort is null &&
                Uri.TryCreate(redirect.TargetUrl, UriKind.Absolute, out var address) &&
                address.Scheme is "http" or "https" && address.UserInfo.Length == 0 && address.Fragment.Length == 0,
                "Invalid external redirect target.");
        }
    }

    internal static void ValidateSource(string sourceName, RedirectOptions redirect, GatewayConfiguration config)
    {
        if (redirect.TargetListener is not { } targetName) return;
        ConfigurationValidation.Require(!sourceName.Equals(targetName, StringComparison.OrdinalIgnoreCase), "A listener cannot redirect to itself.");
        var source = config.Listeners[sourceName];
        var target = config.Listeners[targetName];
        if (redirect.TargetHost is null)
        {
            ConfigurationValidation.Require(source.Hosts.Length > 0,
                "A basic source listener requires an explicit advertised redirect host.");
            ConfigurationValidation.Require(target.Hosts.Length == 0 || source.Hosts.All(host =>
                target.Hosts.Any(pattern => pattern.Equals(host, StringComparison.OrdinalIgnoreCase) ||
                    (!host.Contains('*') && GatewayRouter.HostMatches(pattern, host)))),
                "Source listener hostnames must be accepted by the target listener.");
        }
    }

    internal static string Location(HttpRequest request, RedirectOptions redirect, GatewayConfiguration configuration)
    {
        Uri basis;
        if (redirect.TargetListener is { } target)
        {
            var listener = configuration.Listeners[target];
            var scheme = listener.Protocol == ListenerProtocol.Https ? "https" : "http";
            var host = redirect.TargetHost ?? request.Host.Host;
            basis = new UriBuilder(scheme, host, redirect.TargetPort ?? listener.Port).Uri;
        }
        else
        {
            basis = new Uri(redirect.TargetUrl!, UriKind.Absolute);
        }
        var result = basis.GetLeftPart(UriPartial.Path);
        if (redirect.IncludePath)
            result = result.TrimEnd('/') + request.PathBase.Add(request.Path).ToUriComponent();
        var query = basis.Query;
        if (redirect.IncludeQueryString && request.QueryString.HasValue)
            query += (query.Length == 0 ? "?" : "&") + request.QueryString.Value![1..];
        return result + query;
    }
}
