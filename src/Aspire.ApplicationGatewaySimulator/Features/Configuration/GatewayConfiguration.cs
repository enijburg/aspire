using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.GatewaySimulators;
using Aspire.ApplicationGatewaySimulator.Features.TlsPolicies;

namespace Aspire.ApplicationGatewaySimulator.Features.Configuration;

internal sealed class GatewayConfiguration
{
    public string? TlsPolicy { get; set; }
    public Dictionary<string, TlsPolicyDefinition> TlsPolicies { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? WafPolicy { get; set; }
    public Dictionary<string, string> WafPolicyFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? MembershipFile { get; set; }
    public bool AccessLogsEnabled { get; set; } = true;
    public Dictionary<string, RedirectOptions> Redirects { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<int, string> ErrorPages { get; set; } = new();
    public string? SyntheticKeyHeader { get; set; }
    public Dictionary<string, ListenerOptions> Listeners { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PoolOptions> BackendPools { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, BackendSettingsOptions> BackendSettings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, RuleOptions> RoutingRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ProbeOptions> HealthProbes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> RewriteRuleFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? DefinitionFile { get; set; }

    internal static GatewayConfiguration Load(IConfiguration configuration)
    {
        var gateway = configuration.GetSection("Gateway");
        if (gateway.GetChildren().Any(child => !child.Key.Equals("ApplicationGateway", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Application Gateway requires the named Gateway:ApplicationGateway topology.");
        var section = gateway.GetSection("ApplicationGateway");
        if (!section.Exists())
            throw new InvalidOperationException("Application Gateway requires a named topology.");
        var file = section["DefinitionFile"];
        var result = file is null ? new GatewayConfiguration() :
            JsonSerializer.Deserialize<GatewayConfiguration>(File.ReadAllText(file), JsonOptions)
                ?? throw new InvalidOperationException("Empty gateway definition.");
        section.Bind(result, binder => binder.ErrorOnUnknownConfiguration = true);
        result.TlsPolicies = Normalize(result.TlsPolicies);
        result.WafPolicyFiles = Normalize(result.WafPolicyFiles);
        result.Redirects = Normalize(result.Redirects);
        result.Listeners = Normalize(result.Listeners);
        result.BackendPools = Normalize(result.BackendPools);
        result.BackendSettings = Normalize(result.BackendSettings);
        result.RoutingRules = Normalize(result.RoutingRules);
        result.HealthProbes = Normalize(result.HealthProbes);
        result.RewriteRuleFiles = Normalize(result.RewriteRuleFiles);
        foreach (var pool in result.BackendPools.Values) pool.Destinations = Normalize(pool.Destinations);
        if (result.SyntheticKeyHeader is { } header &&
            (!SyntheticKey.IsHeaderName(header) || !header.StartsWith("X-", StringComparison.OrdinalIgnoreCase) ||
             header.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
             ForwardedHeaders.AzureHeaders.IsGenerated(header)))
        {
            throw new InvalidOperationException("Synthetic identity must use a dedicated X- header.");
        }
        return result;
    }

    private static Dictionary<string, T> Normalize<T>(Dictionary<string, T> values) =>
        new(values, StringComparer.OrdinalIgnoreCase);

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
}

internal enum ListenerProtocol { Https, Http }
internal enum ClientAuthentication { None, Strict, Passthrough }
internal enum HostSelection { Preserve, BackendAddress, Override }

internal sealed class ListenerOptions
{
    public string? WafPolicy { get; set; }
    public ListenerProtocol Protocol { get; set; }
    public string[] RevokedClientFingerprints { get; set; } = [];
    public Dictionary<int, string> ErrorPages { get; set; } = new();
    public string[] Hosts { get; set; } = [];
    public int Port { get; set; } = GatewayTls.HttpsPort;
    public string? Certificate { get; set; }
    public string? Key { get; set; }
    public ClientAuthentication Authentication { get; set; }
    public string? TrustedCa { get; set; }
    public bool VerifyIssuerDn { get; set; }
    public string? TlsPolicy { get; set; }
    public bool EnableHttp2 { get; set; }
}

internal sealed class PoolOptions
{
    public Dictionary<string, string> Destinations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class BackendSettingsOptions
{
    public int TimeoutSeconds { get; set; } = 20;
    public bool CookieBasedAffinity { get; set; }
    public string AffinityCookieName { get; set; } = "ApplicationGatewayAffinity";
    public int ConnectionDrainingSeconds { get; set; } = 30;
    public bool AllowHttp { get; set; }
    public HostSelection HostSelection { get; set; }
    public string? HostName { get; set; }
    public string? SniName { get; set; }
    public string? PathOverride { get; set; }
    public string? TrustedCa { get; set; }
    public string? SimulatorClientCertificate { get; set; }
    public string? SimulatorClientKey { get; set; }
    public string? Probe { get; set; }
}

internal sealed class RuleOptions
{
    public string Listener { get; set; } = "";
    public int Priority { get; set; }
    public string? Pool { get; set; }
    public string? Settings { get; set; }
    public string? Redirect { get; set; }
    public string? RewriteRuleSet { get; set; }
    public PathRuleOptions[] Paths { get; set; } = [];
}

internal sealed class PathRuleOptions
{
    public string? WafPolicy { get; set; }
    public string[] Patterns { get; set; } = [];
    public string? Pool { get; set; }
    public string? Settings { get; set; }
    public string? Redirect { get; set; }
    public string? RewriteRuleSet { get; set; }
}

internal sealed class ProbeOptions
{
    public string Path { get; set; } = "/";
    public string? Host { get; set; }
    public string? Protocol { get; set; }
    public int? Port { get; set; }
    public int IntervalSeconds { get; set; } = 30;
    public int TimeoutSeconds { get; set; } = 30;
    public int UnhealthyThreshold { get; set; } = 3;
    public string StatusCodes { get; set; } = "200-399";
    public string? BodyContains { get; set; }
}

internal sealed class RedirectOptions
{
    public int StatusCode { get; set; } = 301;
    public string? TargetListener { get; set; }
    public string? TargetUrl { get; set; }
    public string? TargetHost { get; set; }
    public int? TargetPort { get; set; }
    public bool IncludePath { get; set; } = true;
    public bool IncludeQueryString { get; set; } = true;
}
