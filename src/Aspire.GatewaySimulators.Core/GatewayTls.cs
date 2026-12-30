using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Aspire.GatewaySimulators;

/// <summary>Configures a dedicated HTTPS data listener and HTTP health-only listener.</summary>
public sealed class GatewayTls : IDisposable
{
    /// <summary>Data-plane container port.</summary>
    public const int HttpsPort = 8443;
    /// <summary>Health-only container port.</summary>
    public const int HealthPort = 8080;

    private readonly List<IDisposable> _owned = [];

    /// <summary>Configures Kestrel using explicit certificates; no insecure fallback is permitted.</summary>
    public void Configure(WebApplicationBuilder builder, GatewayOptions options)
    {
        var server = Own(LoadCertificate(options.ServerCertificate, options.ServerKey));
        if (options.RequireClientCertificate && string.IsNullOrWhiteSpace(options.TrustedClientCa))
        {
            throw new InvalidOperationException("Client authentication requires trusted CA certificates.");
        }
        if (!options.RequireClientCertificate &&
            (!string.IsNullOrWhiteSpace(options.TrustedClientCa) ||
             !string.IsNullOrWhiteSpace(options.TrustedClientCertificate)))
        {
            throw new InvalidOperationException("Client trust requires mutual TLS.");
        }

        var roots = string.IsNullOrWhiteSpace(options.TrustedClientCa)
            ? null : OwnRoots(options.TrustedClientCa);
        var pin = string.IsNullOrWhiteSpace(options.TrustedClientCertificate)
            ? null : Own(X509CertificateLoader.LoadCertificateFromFile(options.TrustedClientCertificate));

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ListenAnyIP(HealthPort, endpoint => endpoint.Protocols = HttpProtocols.Http1);
            kestrel.ListenAnyIP(HttpsPort, endpoint =>
            {
                endpoint.UseHttps(https =>
                {
                    https.ServerCertificate = server;
                    https.ClientCertificateMode = options.RequireClientCertificate
                        ? ClientCertificateMode.RequireCertificate : ClientCertificateMode.NoCertificate;
                    if (roots is not null)
                    {
                        https.ClientCertificateValidation = (certificate, chain, _) =>
                            CertificateTrust.Validate(certificate, chain, roots,
                                CertificateTrust.ClientAuthentication, pin);
                    }
                });
            });
        });
    }

    /// <summary>Configures an outgoing TLS connection with optional explicit root and client certificate.</summary>
    public Action<SocketsHttpHandler> CreateBackendConfiguration(GatewayOptions options)
    {
        var roots = string.IsNullOrWhiteSpace(options.BackendCa)
            ? null : OwnRoots(options.BackendCa);
        var client = string.IsNullOrWhiteSpace(options.BackendClientCertificate) &&
                     string.IsNullOrWhiteSpace(options.BackendClientKey)
            ? null : Own(LoadCertificate(options.BackendClientCertificate, options.BackendClientKey));

        return handler =>
        {
            if (roots is not null)
            {
                handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                    CertificateTrust.ValidateServer(certificate, chain, errors, roots);
            }
            if (client is not null)
            {
                handler.SslOptions.ClientCertificates = new X509CertificateCollection { client };
            }
        };
    }

    /// <summary>Loads a PEM certificate and its private key.</summary>
    public static X509Certificate2 LoadCertificate(string? certificate, string? key)
    {
        if (string.IsNullOrWhiteSpace(certificate) || string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException("A certificate and private key are both required.");
        }
        var loaded = X509Certificate2.CreateFromPemFile(certificate, key);
        if (!OperatingSystem.IsWindows())
        {
            return loaded;
        }

        // Schannel needs a usable persisted private key for client authentication.
        using (loaded)
        {
            var pfx = loaded.Export(X509ContentType.Pkcs12);
            try
            {
                return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var item in _owned)
        {
            item.Dispose();
        }
        _owned.Clear();
    }

    private X509Certificate2Collection OwnRoots(string path)
    {
        var roots = CertificateTrust.LoadRoots(path);
        foreach (var root in roots)
        {
            Own(root);
        }
        return roots;
    }

    private T Own<T>(T certificate) where T : IDisposable
    {
        _owned.Add(certificate);
        return certificate;
    }
}
