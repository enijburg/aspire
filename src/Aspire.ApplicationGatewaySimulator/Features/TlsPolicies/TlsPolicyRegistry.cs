using System.Net.Security;
using System.Security.Authentication;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;

namespace Aspire.ApplicationGatewaySimulator.Features.TlsPolicies;

internal enum TlsPolicyType { Predefined, CustomV2 }

internal sealed class TlsPolicyDefinition
{
    public TlsPolicyType PolicyType { get; set; }
    public string? PolicyName { get; set; }
    public string? MinimumProtocolVersion { get; set; }
    public string[] CipherSuites { get; set; } = [];
}

internal sealed record TlsPolicyProfile(SslProtocols Protocols, TlsCipherSuite[] Ciphers)
{
    internal CipherSuitesPolicy CreateCipherPolicy()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Application Gateway TLS policy enforcement requires the Linux simulator container.");
        return new CipherSuitesPolicy(Ciphers);
    }
}

internal sealed class TlsPolicyRegistry
{
    private static readonly TlsCipherSuite[] Tls13 =
    [
        TlsCipherSuite.TLS_AES_256_GCM_SHA384, TlsCipherSuite.TLS_AES_128_GCM_SHA256
    ];
    private static readonly TlsCipherSuite[] Gcm =
    [
        TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384, TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256
    ];
    private static readonly TlsCipherSuite[] Cbc =
    [
        TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA384, TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA256,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_CBC_SHA384, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA256
    ];

    private readonly Dictionary<string, TlsPolicyProfile> _named;
    private readonly TlsPolicyProfile _default;

    internal TlsPolicyRegistry(GatewayConfiguration configuration)
    {
        _named = configuration.TlsPolicies.ToDictionary(pair => pair.Key, pair => Compile(pair.Value), StringComparer.OrdinalIgnoreCase);
        _default = configuration.TlsPolicy is { } policy ? Get(policy) :
            Compile(new() { PolicyName = "AppGwSslPolicy20220101" });
        foreach (var listener in configuration.Listeners.Values)
        {
            ConfigurationValidation.Require(listener.Protocol == ListenerProtocol.Https || listener.TlsPolicy is null,
                "Plaintext listener cannot attach a TLS policy.");
            if (listener.TlsPolicy is { } name) _ = Get(name);
        }
    }

    internal TlsPolicyProfile Resolve(ListenerOptions listener) =>
        listener.TlsPolicy is { } name ? Get(name) : _default;

    private TlsPolicyProfile Get(string name) =>
        _named.TryGetValue(name, out var profile) ? profile :
            throw new InvalidOperationException("Unknown named gateway TLS policy.");

    internal static TlsPolicyProfile Compile(TlsPolicyDefinition definition)
    {
        ConfigurationValidation.Require(Enum.IsDefined(definition.PolicyType), "Unsupported TLS policy type.");
        if (definition.PolicyType == TlsPolicyType.Predefined)
        {
            ConfigurationValidation.Require(definition.MinimumProtocolVersion is null && definition.CipherSuites.Length == 0,
                "Predefined TLS policy cannot override versions or cipher suites.");
            var ciphers = definition.PolicyName switch
            {
                "AppGwSslPolicy20220101" => Tls13.Concat(Gcm).Concat(Cbc).ToArray(),
                "AppGwSslPolicy20220101S" => Tls13.Concat(Gcm).ToArray(),
                _ => throw new InvalidOperationException("Only modern 2022 predefined TLS policies are supported.")
            };
            return new(SslProtocols.Tls12 | SslProtocols.Tls13, ciphers);
        }

        ConfigurationValidation.Require(definition.PolicyName is null && definition.MinimumProtocolVersion is "1.2" or "1.3" &&
            definition.CipherSuites.Length <= 8 && definition.CipherSuites.Distinct(StringComparer.Ordinal).Count() == definition.CipherSuites.Length,
            "Invalid CustomV2 TLS policy.");
        if (definition.MinimumProtocolVersion == "1.3")
        {
            ConfigurationValidation.Require(definition.CipherSuites.Length == 0, "TLS 1.3 cipher suites are fixed; omit the TLS 1.2 list.");
            return new(SslProtocols.Tls13, [.. Tls13]);
        }
        ConfigurationValidation.Require(definition.CipherSuites.Length > 0, "CustomV2 with TLS 1.2 requires at least one TLS 1.2 suite.");
        var allowed = Gcm.Concat(Cbc).ToDictionary(cipher => cipher.ToString(), StringComparer.Ordinal);
        var selected = definition.CipherSuites.Select(name => allowed.TryGetValue(name, out var cipher) ? cipher :
            throw new InvalidOperationException("Unsupported CustomV2 TLS 1.2 cipher suite.")).ToArray();
        return new(SslProtocols.Tls12 | SslProtocols.Tls13, Tls13.Concat(selected).ToArray());
    }
}
