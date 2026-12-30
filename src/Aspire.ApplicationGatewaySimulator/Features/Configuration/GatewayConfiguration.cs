using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.GatewaySimulators;

namespace Aspire.ApplicationGatewaySimulator.Features.Configuration;

internal sealed class GatewayConfiguration
{
    public bool AzureCompatibility { get; set; } = true;
    public Dictionary<string, ListenerOptions> Listeners { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PoolOptions> BackendPools { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, BackendSettingsOptions> BackendSettings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, RuleOptions> RoutingRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ProbeOptions> HealthProbes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> RewriteRuleFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? DefinitionFile { get; set; }

    internal static GatewayConfiguration Load(IConfiguration configuration, GatewayOptions legacy)
    {
        var section = configuration.GetSection("Gateway:ApplicationGateway");
        var file = section["DefinitionFile"];
        var result = file is null ? new GatewayConfiguration() :
            JsonSerializer.Deserialize<GatewayConfiguration>(File.ReadAllText(file), JsonOptions)
                ?? throw new InvalidOperationException("Empty gateway definition.");
        section.Bind(result, binder => binder.ErrorOnUnknownConfiguration = true);
        result.Listeners = Normalize(result.Listeners);
        result.BackendPools = Normalize(result.BackendPools);
        result.BackendSettings = Normalize(result.BackendSettings);
        result.RoutingRules = Normalize(result.RoutingRules);
        result.HealthProbes = Normalize(result.HealthProbes);
        result.RewriteRuleFiles = Normalize(result.RewriteRuleFiles);
        foreach (var pool in result.BackendPools.Values) pool.Destinations = Normalize(pool.Destinations);
        if (result.Listeners.Count == 0 && result.RoutingRules.Count == 0 &&
            result.BackendPools.Count == 0 && result.BackendSettings.Count == 0)
        {
            result.Listeners.Add("default", new ListenerOptions
            {
                Certificate = legacy.ServerCertificate, Key = legacy.ServerKey,
                Authentication = legacy.RequireClientCertificate ? ClientAuthentication.Strict : ClientAuthentication.None,
                TrustedCa = legacy.TrustedClientCa, PinnedCertificate = legacy.TrustedClientCertificate
            });
            result.BackendPools.Add("default", new PoolOptions
            {
                Destinations = new() { ["primary"] = legacy.BackendAddress ?? "" }
            });
            result.BackendSettings.Add("default", new BackendSettingsOptions
            {
                TrustedCa = legacy.BackendCa, ClientCertificate = legacy.BackendClientCertificate,
                ClientKey = legacy.BackendClientKey, AllowHttp = legacy.AllowInsecureHttpBackend,
                TimeoutSeconds = configuration.GetValue<int?>("Gateway:BackendTimeoutSeconds") ?? 20
            });
            var rule = new RuleOptions { Listener = "default", Priority = 100 };
            if (legacy.RoutePrefix == "/")
            {
                rule.Pool = "default";
                rule.Settings = "default";
            }
            else
            {
                var prefix = legacy.RoutePrefix.TrimEnd('/');
                rule.Paths = [new PathRuleOptions { Patterns = [prefix, prefix + "/*"], Pool = "default", Settings = "default" }];
            }
            result.RoutingRules.Add("default", rule);
        }
        else if (legacy.BackendAddress is not null || legacy.ServerCertificate is not null ||
                 legacy.ServerKey is not null || legacy.RequireClientCertificate ||
                 legacy.TrustedClientCa is not null || legacy.TrustedClientCertificate is not null ||
                 legacy.BackendCa is not null || legacy.BackendClientCertificate is not null ||
                 legacy.BackendClientKey is not null || legacy.AllowInsecureHttpBackend ||
                 legacy.RoutePrefix != "/" || configuration["Gateway:BackendTimeoutSeconds"] is not null)
        {
            throw new InvalidOperationException("Do not mix legacy backend/listener options with a named gateway topology.");
        }
        if (legacy.SyntheticKeyHeader is { } header &&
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

internal enum ClientAuthentication { None, Strict, Passthrough }
internal enum HostSelection { Preserve, BackendAddress, Override }

internal sealed class ListenerOptions
{
    public string[] Hosts { get; set; } = [];
    public int Port { get; set; } = GatewayTls.HttpsPort;
    public string? Certificate { get; set; }
    public string? Key { get; set; }
    public ClientAuthentication Authentication { get; set; }
    public string? TrustedCa { get; set; }
    public string? PinnedCertificate { get; set; }
    public bool VerifyIssuerDn { get; set; }
    public string MinimumTlsVersion { get; set; } = "1.2";
    public bool EnableHttp2 { get; set; }
}

internal sealed class PoolOptions
{
    public Dictionary<string, string> Destinations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class BackendSettingsOptions
{
    public int TimeoutSeconds { get; set; } = 20;
    public bool AllowHttp { get; set; }
    public HostSelection HostSelection { get; set; }
    public string? HostName { get; set; }
    public string? SniName { get; set; }
    public string? PathOverride { get; set; }
    public string? TrustedCa { get; set; }
    public string? ClientCertificate { get; set; }
    public string? ClientKey { get; set; }
    public string? Probe { get; set; }
}

internal sealed class RuleOptions
{
    public string Listener { get; set; } = "";
    public int Priority { get; set; }
    public string? Pool { get; set; }
    public string? Settings { get; set; }
    public string? RewriteRuleSet { get; set; }
    public PathRuleOptions[] Paths { get; set; } = [];
}

internal sealed class PathRuleOptions
{
    public string[] Patterns { get; set; } = [];
    public string Pool { get; set; } = "";
    public string Settings { get; set; } = "";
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
