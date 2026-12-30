using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.GatewaySimulators;

namespace Aspire.Hosting.ApplicationGatewaySimulator;

/// <summary>Azure-compatible named Application Gateway topology and rewrite configuration.</summary>
public static class ApplicationGatewayTopologyExtensions
{
    private const string Prefix = "ApplicationGateway__";

    /// <summary>Extracts exactly one synthetic identity from a strictly authenticated certificate and replaces the inbound header.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithSyntheticKeyHeader(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string headerName = "X-Synthetic-Key") =>
        Set(resource, "SyntheticKeyHeader", headerName);

    /// <summary>Mounts a static JSON topology; named configuration extensions can supply dynamic Aspire endpoints and certificates.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithGatewayConfiguration(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/gateway/topology.json", Prefix + "DefinitionFile");

    /// <summary>Adds an HTTPS listener or virtual host; listeners on the same port share an Aspire endpoint.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithListener(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string name, string certificate, string privateKey,
        string[]? hosts = null, int port = 8443, string authentication = "None", bool enableHttp2 = false,
        string minimumTlsVersion = "1.2")
    {
        name = Identifier(name);
        var key = $"Listeners__{name}__";
        resource = GatewaySimulatorHosting.Mount(resource, certificate, $"/gateway/{name}-server.pem", Prefix + key + "Certificate");
        resource = GatewaySimulatorHosting.Mount(resource, privateKey, $"/gateway/{name}-server.key", Prefix + key + "Key");
        Set(resource, key + "Port", Number(port));
        Set(resource, key + "Authentication", authentication);
        Set(resource, key + "EnableHttp2", enableHttp2.ToString());
        Set(resource, key + "MinimumTlsVersion", minimumTlsVersion);
        for (var index = 0; index < (hosts?.Length ?? 0); index++)
            Set(resource, key + "Hosts__" + Number(index), hosts![index]);
        return resource;
    }

    /// <summary>Mounts a listener's trusted client CA chain and optionally checks the immediate issuer DN.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithListenerTrust(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string name, string ca, bool verifyIssuerDn = false)
    {
        name = Identifier(name);
        var key = $"Listeners__{name}__";
        Set(resource, key + "VerifyIssuerDn", verifyIssuerDn.ToString());
        return GatewaySimulatorHosting.Mount(resource, ca, $"/gateway/{name}-client-ca.pem", Prefix + key + "TrustedCa");
    }

    /// <summary>Exposes an additional HTTPS port (the default port 8443 already has the https endpoint).</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithGatewayListenerEndpoint(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string name, int targetPort, bool external = false)
    {
        if (targetPort is <= 0 or > 65535 or 8080 or 8443)
            throw new ArgumentOutOfRangeException(nameof(targetPort));
        return resource.WithHttpsEndpoint(targetPort: targetPort, name: Identifier(name), isProxied: false)
            .WithEndpoint(name, endpoint => endpoint.IsExternal = external);
    }

    /// <summary>Registers a named backend pool member using an Aspire endpoint reference.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithBackendDestination(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string pool, string name, EndpointReference backend) =>
        resource.WithEnvironment("Gateway__" + Prefix + $"BackendPools__{Identifier(pool)}__Destinations__{Identifier(name)}", backend);

    /// <summary>Registers a named backend pool member using an absolute URL.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithBackendDestination(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string pool, string name, string address) =>
        Set(resource, $"BackendPools__{Identifier(pool)}__Destinations__{Identifier(name)}", address);

    /// <summary>Configures named backend HTTP settings, host selection, independent SNI, path override and health probe.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithBackendSettings(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string name, int timeoutSeconds = 20,
        string hostSelection = "Preserve", string? hostName = null, string? sniName = null,
        string? pathOverride = null, string? probe = null, bool allowHttp = false)
    {
        var key = $"BackendSettings__{Identifier(name)}__";
        Set(resource, key + "TimeoutSeconds", Number(timeoutSeconds));
        Set(resource, key + "HostSelection", hostSelection);
        Set(resource, key + "AllowHttp", allowHttp.ToString());
        if (hostName is not null) Set(resource, key + "HostName", hostName);
        if (sniName is not null) Set(resource, key + "SniName", sniName);
        if (pathOverride is not null) Set(resource, key + "PathOverride", pathOverride);
        if (probe is not null) Set(resource, key + "Probe", Identifier(probe));
        return resource;
    }

    /// <summary>Mounts the CA bundle for one named backend settings object.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithBackendSettingsTrust(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string name, string ca) =>
        GatewaySimulatorHosting.Mount(resource, ca, $"/gateway/{Identifier(name)}-backend-ca.pem",
            Prefix + $"BackendSettings__{name}__TrustedCa");

    /// <summary>Explicit local-test extension: presents a certificate to a named HTTPS backend, unlike Azure Application Gateway.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithSimulatorBackendClientCertificate(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string name, string certificate, string privateKey)
    {
        name = Identifier(name);
        var key = Prefix + $"BackendSettings__{name}__";
        return GatewaySimulatorHosting.Mount(
            GatewaySimulatorHosting.Mount(resource, certificate, $"/gateway/{name}-peer.pem", key + "SimulatorClientCertificate"),
            privateKey, $"/gateway/{name}-peer.key", key + "SimulatorClientKey");
    }

    /// <summary>Registers a priority-ordered listener rule with optional default pool/settings and rewrite set.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithRoutingRule(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string name, string listener, int priority,
        string? pool = null, string? settings = null, string? rewriteRuleSet = null)
    {
        var key = $"RoutingRules__{Identifier(name)}__";
        Set(resource, key + "Listener", Identifier(listener));
        Set(resource, key + "Priority", Number(priority));
        if (pool is not null) Set(resource, key + "Pool", Identifier(pool));
        if (settings is not null) Set(resource, key + "Settings", Identifier(settings));
        if (rewriteRuleSet is not null) Set(resource, key + "RewriteRuleSet", Identifier(rewriteRuleSet));
        return resource;
    }

    /// <summary>Registers an ordered path rule within a listener's path map.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithPathRule(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string rule, int order,
        string[] patterns, string pool, string settings, string? rewriteRuleSet = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(order);
        var key = $"RoutingRules__{Identifier(rule)}__Paths__{Number(order)}__";
        Set(resource, key + "Pool", Identifier(pool));
        Set(resource, key + "Settings", Identifier(settings));
        if (rewriteRuleSet is not null) Set(resource, key + "RewriteRuleSet", Identifier(rewriteRuleSet));
        for (var index = 0; index < patterns.Length; index++)
            Set(resource, key + "Patterns__" + Number(index), patterns[index]);
        return resource;
    }

    /// <summary>Registers a custom active backend health probe.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithHealthProbe(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string name, string path = "/",
        string? host = null, string? protocol = null, int? port = null, int intervalSeconds = 30,
        int timeoutSeconds = 30, int unhealthyThreshold = 3, string statusCodes = "200-399", string? bodyContains = null)
    {
        var key = $"HealthProbes__{Identifier(name)}__";
        Set(resource, key + "Path", path);
        if (host is not null) Set(resource, key + "Host", host);
        if (protocol is not null) Set(resource, key + "Protocol", protocol);
        if (port is not null) Set(resource, key + "Port", Number(port.Value));
        Set(resource, key + "IntervalSeconds", Number(intervalSeconds));
        Set(resource, key + "TimeoutSeconds", Number(timeoutSeconds));
        Set(resource, key + "UnhealthyThreshold", Number(unhealthyThreshold));
        Set(resource, key + "StatusCodes", statusCodes);
        if (bodyContains is not null) Set(resource, key + "BodyContains", bodyContains);
        return resource;
    }

    /// <summary>Mounts a read-only JSON rewrite rule set.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithRewriteRuleSet(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string name, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, $"/gateway/{Identifier(name)}-rewrite.json",
            Prefix + $"RewriteRuleFiles__{name}");

    private static IResourceBuilder<ApplicationGatewaySimulatorResource> Set(
        IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string key, string value) =>
        resource.WithEnvironment("Gateway__" + Prefix + key, value);

    private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static string Identifier(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains("__", StringComparison.Ordinal) ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Expected a nonempty synthetic configuration identifier.", nameof(name));
        return name;
    }
}
