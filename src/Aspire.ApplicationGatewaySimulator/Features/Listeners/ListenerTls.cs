using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Aspire.GatewaySimulators;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.Routing;
using Aspire.ApplicationGatewaySimulator.Features.MutualTls;
using Aspire.ApplicationGatewaySimulator.Features.TlsPolicies;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Aspire.ApplicationGatewaySimulator.Features.Listeners;

internal sealed class ListenerTls : IDisposable
{
    private readonly Dictionary<string, Profile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConnectionState> _connections = new();
    private readonly List<X509Certificate2> _certificates = [];

    internal void Configure(WebApplicationBuilder builder, GatewayConfiguration configuration, GatewayRouter router)
    {
        var policies = new TlsPolicyRegistry(configuration);
        foreach (var (name, listener) in configuration.Listeners)
        {
            if (listener.Protocol == ListenerProtocol.Http) continue;
            var server = GatewayTls.LoadCertificate(listener.Certificate, listener.Key);
            _certificates.Add(server);
            var roots = listener.TrustedCa is null ? new X509Certificate2Collection() :
                CertificateTrust.LoadRoots(listener.TrustedCa);
            _certificates.AddRange(roots.Cast<X509Certificate2>());
            var policy = policies.Resolve(listener);
            _profiles.Add(name, new(listener, server, roots, new ClientRevocation(listener.RevokedClientFingerprints),
                policy.Protocols, policy.CreateCipherPolicy()));
        }
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ListenAnyIP(GatewayTls.HealthPort, endpoint => endpoint.Protocols = HttpProtocols.Http1);
            foreach (var group in configuration.Listeners.Values.GroupBy(listener => listener.Port))
            {
                var port = group.Key;
                kestrel.ListenAnyIP(port, endpoint =>
                {
                    if (group.First().Protocol == ListenerProtocol.Http)
                    {
                        endpoint.Protocols = HttpProtocols.Http1;
                        return;
                    }
                    endpoint.Protocols = group.First().EnableHttp2 ? HttpProtocols.Http1AndHttp2 : HttpProtocols.Http1;
                    endpoint.UseHttps(new TlsHandshakeCallbackOptions
                    {
                        OnConnection = context =>
                        {
                            var match = router.FindListener(port, context.ClientHelloInfo.ServerName);
                            if (match is null) throw new AuthenticationException("No configured TLS listener matches SNI.");
                            var name = match.Value.Value.Listener;
                            var profile = _profiles[name];
                            var state = new ConnectionState(name, profile.Options.Authentication);
                            var id = context.Connection.ConnectionId;
                            _connections[id] = state;
                            context.Connection.ConnectionClosed.Register(() => _connections.TryRemove(id, out _));
                            var ssl = new SslServerAuthenticationOptions
                            {
                                ServerCertificate = profile.Server,
                                EnabledSslProtocols = profile.Protocols,
                                CipherSuitesPolicy = profile.CipherPolicy,
                                AllowTlsResume = false,
                                ClientCertificateRequired = profile.Options.Authentication != ClientAuthentication.None,
                                RemoteCertificateValidationCallback = (_, certificate, chain, _) =>
                                {
                                    if (state.Authentication == ClientAuthentication.Strict && certificate is not null)
                                    {
                                        using var converted = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                                        state.Revoked = profile.Revocation.IsRevoked(converted);
                                        state.Verified = !state.Revoked && CertificateTrust.Validate(converted, chain, profile.Roots,
                                            CertificateTrust.ClientAuthentication) &&
                                            (!profile.Options.VerifyIssuerDn || VerifyIssuer(converted, profile.Roots));
                                    }
                                    // Azure strict-mode rejection is enforced before any data-plane processing,
                                    // allowing an HTTP 400 where the TLS stack permits the handshake.
                                    return true;
                                }
                            };
                            return ValueTask.FromResult(ssl);
                        }
                    });
                });
            }
        });
    }

    internal ConnectionState? GetConnection(HttpContext context) =>
        _connections.TryGetValue(context.Connection.Id, out var state) ? state : null;

    internal static bool VerifyIssuer(X509Certificate2 leaf, X509Certificate2Collection authorities) =>
        authorities.Cast<X509Certificate2>().Any(authority =>
            authority.SubjectName.RawData.AsSpan().SequenceEqual(leaf.IssuerName.RawData));

    public void Dispose()
    {
        foreach (var certificate in _certificates) certificate.Dispose();
        _certificates.Clear();
    }

    private sealed record Profile(ListenerOptions Options, X509Certificate2 Server,
        X509Certificate2Collection Roots, ClientRevocation Revocation, SslProtocols Protocols, CipherSuitesPolicy CipherPolicy);
}

internal sealed record ConnectionState(string Listener, ClientAuthentication Authentication)
{
    internal bool Verified { get; set; }
    internal bool Revoked { get; set; }
}
