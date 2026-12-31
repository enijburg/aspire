using Aspire.GatewaySimulators;
using Aspire.ApplicationGatewaySimulator.Features.HealthProbes;
using Aspire.ApplicationGatewaySimulator.Features.RewriteRules;
using Aspire.ApplicationGatewaySimulator.Features.Redirection;
using Aspire.ApplicationGatewaySimulator.Features.MutualTls;
using Aspire.ApplicationGatewaySimulator.Features.SessionAffinity;
using Aspire.ApplicationGatewaySimulator.Features.TlsPolicies;

namespace Aspire.ApplicationGatewaySimulator.Features.Configuration;

internal static class ConfigurationValidation
{
    internal static void Validate(GatewayConfiguration config,
        IReadOnlyDictionary<string, RewriteRuleSet> rewrites)
    {
        Require(config.Listeners.Count > 0 && config.RoutingRules.Count > 0, "A complete named gateway topology is required.");
        _ = new TlsPolicyRegistry(config);
        foreach (var listener in config.Listeners.Values)
        {
            Require(listener.Port is > 0 and <= 65535 && listener.Port != GatewayTls.HealthPort,
                "Invalid listener port.");
            Require(Enum.IsDefined(listener.Protocol), "Invalid listener protocol.");
            if (listener.Protocol == ListenerProtocol.Https)
                Require(!string.IsNullOrWhiteSpace(listener.Certificate) && !string.IsNullOrWhiteSpace(listener.Key),
                    "An HTTPS listener certificate and private key are required.");
            else
                Require(listener.Certificate is null && listener.Key is null &&
                    listener.Authentication == ClientAuthentication.None && !listener.EnableHttp2,
                    "HTTP listeners cannot configure TLS, client authentication, or HTTP/2.");
            ClientRevocation.Validate(listener.RevokedClientFingerprints, listener.Authentication);
            Require(Enum.IsDefined(listener.Authentication),
                "Invalid TLS profile.");
            Require(listener.Hosts.All(host => IsHost(host.StartsWith("*.") ? host[2..] : host)),
                "Only exact and leading wildcard DNS hosts are supported.");
            Require(listener.Authentication == ClientAuthentication.Strict
                ? !string.IsNullOrWhiteSpace(listener.TrustedCa)
                : listener.TrustedCa is null && !listener.VerifyIssuerDn,
                "Strict client authentication requires trust; other modes must not configure client trust.");

        }
        foreach (var group in config.Listeners.Values.GroupBy(listener => listener.Port))
        {
            Require(group.Count(listener => listener.Hosts.Length == 0) <= 1, "Only one basic listener per port is permitted.");
            Require(group.Select(listener => listener.Protocol).Distinct().Count() == 1,
                "Listeners sharing a port must use the same protocol.");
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
            Require(settings.ConnectionDrainingSeconds is >= 0 and <= 3600 && AffinityCookies.ValidName(settings.AffinityCookieName),
                "Invalid draining duration or affinity cookie name.");
            Require(settings.TimeoutSeconds is >= 1 and <= 86400 && Enum.IsDefined(settings.HostSelection),
                "Invalid backend settings.");
            Require(settings.HostSelection == HostSelection.Override ? IsHost(settings.HostName) : settings.HostName is null,
                "HostName requires explicit Override host selection.");
            Require(settings.SniName is null || IsHost(settings.SniName), "Invalid SNI name.");
            Require(settings.PathOverride is null || ValidPath(settings.PathOverride), "Invalid backend path override.");
            Require((settings.SimulatorClientCertificate is null) == (settings.SimulatorClientKey is null), "Simulator-only backend client certificate and key must be paired.");
            Require(settings.Probe is null || config.HealthProbes.ContainsKey(settings.Probe), "Unknown backend health probe.");
        }
        foreach (var redirect in config.Redirects.Values)
            GatewayRedirect.Validate(redirect, config);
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
            Require((rule.Pool is null) == (rule.Settings is null) &&
                (rule.Pool is not null || rule.Redirect is not null || rule.Paths.Length > 0),
                "A rule requires a backend target, redirect, or path map.");
            ValidateAction(rule.Listener, rule.Pool, rule.Settings, rule.Redirect, rule.RewriteRuleSet, allowEmpty: rule.Paths.Length > 0);
            Require(rule.RewriteRuleSet is null || rewrites.ContainsKey(rule.RewriteRuleSet), "Unknown rewrite rule set.");
            if (rule.RewriteRuleSet is not null && rule.Paths.Length == 0)
                Require(!rewrites[rule.RewriteRuleSet].Reevaluates, "Basic rules cannot re-evaluate a path map.");

            foreach (var path in rule.Paths)
            {
                Require(path.Patterns.Length > 0 && path.Patterns.All(pattern =>
                    ValidPath(pattern.TrimEnd('*')) && !pattern.TrimEnd('*').Contains('*') &&
                    pattern.Count(c => c == '*') <= 1), "Invalid Azure path pattern.");
                Require(path.RewriteRuleSet is null || rewrites.ContainsKey(path.RewriteRuleSet), "Unknown rewrite rule set.");
                ValidateAction(rule.Listener, path.Pool, path.Settings, path.Redirect, path.RewriteRuleSet, allowEmpty: false);
            }
        }

        // A redirect graph with a listener cycle can never produce a reliable terminal target.
        var redirectGraph = config.RoutingRules.Values.ToDictionary(rule => rule.Listener, rule =>
            rule.Paths.Select(path => path.Redirect).Append(rule.Redirect).Where(name => name is not null)
                .Select(name => config.Redirects[name!].TargetListener).Where(name => name is not null).Select(name => name!).ToArray(),
            StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var listener in redirectGraph.Keys) Visit(listener);

        void Visit(string listener)
        {
            if (visited.Contains(listener)) return;
            Require(visiting.Add(listener), "Listener redirect cycle detected.");
            foreach (var target in redirectGraph[listener]) Visit(target);
            visiting.Remove(listener);
            visited.Add(listener);
        }

        void ValidateAction(string listenerName, string? pool, string? settings, string? redirect, string? rewrite, bool allowEmpty)
        {
            Require((pool is null) == (settings is null) && (pool is null || redirect is null),
                "A route must select either a backend pool/settings or a redirect.");
            if (redirect is not null)
            {
                Require(config.Redirects.ContainsKey(redirect) && rewrite is null, "Unknown redirect or conflicting rewrite.");
                GatewayRedirect.ValidateSource(listenerName, config.Redirects[redirect], config);
            }
            else if (pool is not null)
            {
                if (config.SyntheticKeyHeader is not null)
                    Require(config.Listeners[listenerName].Authentication == ClientAuthentication.Strict,
                        "Synthetic identity extraction requires strict authentication on every forwarding listener.");
                ValidateTarget(pool, settings!);
            }
            else Require(allowEmpty, "A path requires an explicit action.");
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
                Require(uri.Scheme == "https" || (settings.TrustedCa is null && settings.SimulatorClientCertificate is null && settings.SniName is null),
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
