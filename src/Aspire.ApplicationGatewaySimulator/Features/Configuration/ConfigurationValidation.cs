using Aspire.GatewaySimulators;
using Aspire.ApplicationGatewaySimulator.Features.HealthProbes;
using Aspire.ApplicationGatewaySimulator.Features.RewriteRules;

namespace Aspire.ApplicationGatewaySimulator.Features.Configuration;

internal static class ConfigurationValidation
{
    internal static void Validate(GatewayConfiguration config, GatewayOptions legacy,
        IReadOnlyDictionary<string, RewriteRuleSet> rewrites)
    {
        Require(config.Listeners.Count > 0 && config.BackendPools.Count > 0 &&
            config.BackendSettings.Count > 0 && config.RoutingRules.Count > 0, "A complete named gateway topology is required.");
        foreach (var listener in config.Listeners.Values)
        {
            Require(listener.Port is > 0 and <= 65535 && listener.Port != GatewayTls.HealthPort,
                "Invalid listener port.");
            Require(!string.IsNullOrWhiteSpace(listener.Certificate) && !string.IsNullOrWhiteSpace(listener.Key),
                "A listener certificate and private key are required.");
            Require(Enum.IsDefined(listener.Authentication) && listener.MinimumTlsVersion is "1.2" or "1.3",
                "Invalid TLS profile.");
            Require(listener.Hosts.All(host => IsHost(host.StartsWith("*.") ? host[2..] : host)),
                "Only exact and leading wildcard DNS hosts are supported.");
            Require(listener.Authentication == ClientAuthentication.Strict
                ? !string.IsNullOrWhiteSpace(listener.TrustedCa)
                : listener.TrustedCa is null && listener.PinnedCertificate is null && !listener.VerifyIssuerDn,
                "Strict client authentication requires trust; other modes must not configure client trust.");
            if (config.AzureCompatibility)
                Require(listener.PinnedCertificate is null, "Exact client pinning is a simulator-only extension.");
            if (legacy.SyntheticKeyHeader is not null)
                Require(listener.Authentication == ClientAuthentication.Strict,
                    "Synthetic identity extraction requires strict authentication on every listener.");
        }
        foreach (var group in config.Listeners.Values.GroupBy(listener => listener.Port))
        {
            Require(group.Count(listener => listener.Hosts.Length == 0) <= 1, "Only one basic listener per port is permitted.");
            Require(group.Select(listener => listener.EnableHttp2).Distinct().Count() == 1,
                "Listeners sharing a port must agree on HTTP/2.");
        }
        foreach (var pool in config.BackendPools.Values)
        {
            Require(pool.Destinations.Count > 0, "Backend pools require destinations.");
            foreach (var destination in pool.Destinations.Values) ParseDestination(destination);
        }
        foreach (var settings in config.BackendSettings.Values)
        {
            Require(settings.TimeoutSeconds is >= 1 and <= 86400 && Enum.IsDefined(settings.HostSelection),
                "Invalid backend settings.");
            Require(settings.HostSelection == HostSelection.Override ? IsHost(settings.HostName) : settings.HostName is null,
                "HostName requires explicit Override host selection.");
            Require(settings.SniName is null || IsHost(settings.SniName), "Invalid SNI name.");
            Require(settings.PathOverride is null || ValidPath(settings.PathOverride), "Invalid backend path override.");
            Require((settings.ClientCertificate is null) == (settings.ClientKey is null), "Backend client certificate and key must be paired.");
            Require(!config.AzureCompatibility || settings.ClientCertificate is null,
                "Backend mutual TLS is a simulator-only extension and is not supported in Azure compatibility mode.");
            Require(settings.Probe is null || config.HealthProbes.ContainsKey(settings.Probe), "Unknown backend health probe.");
        }
        foreach (var probe in config.HealthProbes.Values)
            ProbeHealth.Validate(probe);

        Require(config.RoutingRules.Values.Select(r => r.Priority).Distinct().Count() == config.RoutingRules.Count,
            "Routing priorities must be unique.");
        Require(config.RoutingRules.Values.Select(r => r.Listener).Distinct(StringComparer.OrdinalIgnoreCase).Count() ==
            config.Listeners.Count && config.RoutingRules.Count == config.Listeners.Count, "Exactly one routing rule per listener is required.");
        foreach (var rule in config.RoutingRules.Values)
        {
            Require(config.Listeners.ContainsKey(rule.Listener) && rule.Priority is >= 1 and <= 20000,
                "Invalid listener reference or routing priority.");
            Require((rule.Pool is null) == (rule.Settings is null) && (rule.Pool is not null || rule.Paths.Length > 0),
                "A rule requires a backend target or a path map.");
            Require(rule.RewriteRuleSet is null || rewrites.ContainsKey(rule.RewriteRuleSet), "Unknown rewrite rule set.");
            if (rule.RewriteRuleSet is not null && rule.Paths.Length == 0)
                Require(!rewrites[rule.RewriteRuleSet].Reevaluates, "Basic rules cannot re-evaluate a path map.");
            if (rule.Pool is not null) ValidateTarget(rule.Pool, rule.Settings!);
            foreach (var path in rule.Paths)
            {
                Require(path.Patterns.Length > 0 && path.Patterns.All(pattern =>
                    ValidPath(pattern.TrimEnd('*')) && !pattern.TrimEnd('*').Contains('*') &&
                    pattern.Count(c => c == '*') <= 1), "Invalid Azure path pattern.");
                Require(path.RewriteRuleSet is null || rewrites.ContainsKey(path.RewriteRuleSet), "Unknown rewrite rule set.");
                ValidateTarget(path.Pool, path.Settings);
            }
        }

        void ValidateTarget(string poolName, string settingsName)
        {
            Require(config.BackendPools.ContainsKey(poolName) && config.BackendSettings.ContainsKey(settingsName),
                "Unknown backend pool or backend settings.");
            var settings = config.BackendSettings[settingsName];
            foreach (var address in config.BackendPools[poolName].Destinations.Values)
            {
                var uri = ParseDestination(address);
                Require(uri.Scheme == "https" || settings.AllowHttp, "HTTP backend requires explicit opt-in.");
                Require(uri.Scheme == "https" || (settings.TrustedCa is null && settings.ClientCertificate is null && settings.SniName is null),
                    "TLS options require HTTPS destinations.");
                if (settings.Probe is { } probeName)
                {
                    var probe = config.HealthProbes[probeName];
                    Require(probe.Protocol != "http" || settings.AllowHttp, "HTTP probe requires HTTP opt-in.");
                }
            }
        }
    }

    internal static Uri ParseDestination(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Invalid backend address.");
        return uri;
    }

    internal static bool ValidPath(string? path) => path is not null && path.StartsWith('/') &&
        !path.StartsWith("//", StringComparison.Ordinal) && !path.Any(c => c is '?' or '#' or '\\' || char.IsControl(c));

    internal static bool IsHost(string? host) => host is not null &&
        Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
