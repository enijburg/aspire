using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Aspire.GatewaySimulators;

/// <summary>Certificate validation against explicit development trust anchors.</summary>
public static class CertificateTrust
{
    /// <summary>Client-authentication extended key usage.</summary>
    public const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";

    /// <summary>Server-authentication extended key usage.</summary>
    public const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    /// <summary>Loads the public certificate chain from a PEM file.</summary>
    public static X509Certificate2Collection LoadRoots(string path)
    {
        var roots = new X509Certificate2Collection();
        roots.ImportFromPemFile(path);
        if (roots.Count == 0 || roots.Cast<X509Certificate2>().Any(c =>
            !c.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority)))
        {
            foreach (var root in roots)
            {
                root.Dispose();
            }
            throw new InvalidOperationException("Trust anchors must contain CA certificates.");
        }
        return roots;
    }

    /// <summary>Validates the incoming leaf, optional pin, usage, validity and explicit custom chain.</summary>
    /// <remarks>Development certificates are short-lived and do not have online revocation infrastructure.</remarks>
    public static bool Validate(
        X509Certificate2 certificate,
        X509Chain? presentedChain,
        X509Certificate2Collection roots,
        string usage,
        X509Certificate2? pinnedCertificate = null)
    {
        if (roots.Count == 0 ||
            certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority) ||
            !certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
                .Any(extension => extension.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == usage)) ||
            (pinnedCertificate is not null &&
             !CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256),
                 pinnedCertificate.GetCertHash(HashAlgorithmName.SHA256))))
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(usage));
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        if (presentedChain is not null)
        {
            foreach (var element in presentedChain.ChainElements.Cast<X509ChainElement>().Skip(1))
            {
                chain.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
        }
        return chain.Build(certificate);
    }

    /// <summary>Validates a server using custom roots without bypassing the TLS hostname check.</summary>
    public static bool ValidateServer(X509Certificate? certificate, X509Chain? chain,
        SslPolicyErrors errors, X509Certificate2Collection roots)
    {
        if (certificate is null ||
            (errors & (SslPolicyErrors.RemoteCertificateNameMismatch |
                       SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
        {
            return false;
        }

        if (certificate is X509Certificate2 certificate2)
        {
            return Validate(certificate2, chain, roots, ServerAuthentication);
        }

        using var converted = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return Validate(converted, chain, roots, ServerAuthentication);
    }
}
