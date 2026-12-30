using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Aspire.GatewaySimulators;
using Aspire.Hosting.DevJwt;

namespace GatewaySimulation.AppHost;

/// <summary>Creates a short-lived, per-run test PKI. No keys are committed or reused.</summary>
public sealed class TestCertificates : IDisposable
{
    private TestCertificates(string directory) => RootDirectory = directory;

    /// <summary>Directory containing generated public certificates and development keys.</summary>
    public string RootDirectory { get; }

    /// <summary>Generates isolated server, external-client and inter-gateway authorities and leaves.</summary>
    public static TestCertificates Create()
    {
        var result = new TestCertificates(Directory.CreateTempSubdirectory("gateway-simulation-").FullName);
        try
        {
            var now = DateTimeOffset.UtcNow;
            using var serverCa = CreateCa("server-ca", now, result.RootDirectory);
            using var clientCa = CreateCa("client-ca", now, result.RootDirectory);
            using var peerCa = CreateCa("peer-ca", now, result.RootDirectory);
            using var otherCa = CreateCa("other-ca", now, result.RootDirectory);

            foreach (var name in new[] { "appgw", "apim", "backend", "policy-fixtures", "appgw-v2" })
            {
                CreateLeaf(result.RootDirectory, name, serverCa, now, server: true);
            }
            CreateLeaf(result.RootDirectory, "alpha", clientCa, now, keyValue: "synthetic-alpha");
            CreateLeaf(result.RootDirectory, "beta", clientCa, now, keyValue: "synthetic-beta");
            CreateLeaf(result.RootDirectory, "denied", clientCa, now, keyValue: "synthetic-denied");
            CreateLeaf(result.RootDirectory, "missing-key", clientCa, now);
            CreateLeaf(result.RootDirectory, "invalid-key", clientCa, now, keyValue: "invalid key");
            CreateLeaf(result.RootDirectory, "duplicate-key", clientCa, now, keyValue: "synthetic-alpha", duplicate: true);
            CreateLeaf(result.RootDirectory, "expired", clientCa, now, keyValue: "synthetic-alpha", expired: true);
            CreateLeaf(result.RootDirectory, "untrusted", otherCa, now, keyValue: "synthetic-alpha");
            CreateLeaf(result.RootDirectory, "appgw-peer", peerCa, now);
            CreateLeaf(result.RootDirectory, "apim-peer", peerCa, now);
            CreateLeaf(result.RootDirectory, "other-peer", peerCa, now);
            using var jwtKey = RSA.Create(2048);
            var jwtKeyFile = Path.Combine(result.RootDirectory, "jwt-signing.key");
            File.WriteAllText(jwtKeyFile, jwtKey.ExportPkcs8PrivateKeyPem());
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(jwtKeyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            var publicKey = jwtKey.ExportParameters(false);
            File.WriteAllText(Path.Combine(result.RootDirectory, "jwt-signing.n"), Base64Url(publicKey.Modulus!));
            File.WriteAllText(Path.Combine(result.RootDirectory, "jwt-signing.e"), Base64Url(publicKey.Exponent!));
            var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            foreach (var name in new[] { "dev-jwt-signing.key", "synthetic-exchange.key", "synthetic-identity.key" })
            {
                using var writer = new StreamWriter(new FileStream(Path.Combine(result.RootDirectory, name), fileOptions));
                writer.Write(JwtTokenFactory.GenerateSigningKey());
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(RootDirectory))
        {
            Directory.Delete(RootDirectory, recursive: true);
        }
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static X509Certificate2 CreateCa(string name, DateTimeOffset now, string directory)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var cert = request.CreateSelfSigned(now.AddDays(-7), now.AddDays(2));
        File.WriteAllText(Path.Combine(directory, name + ".pem"), cert.ExportCertificatePem());
        return cert;
    }

    private static void CreateLeaf(string directory, string name, X509Certificate2 issuer,
        DateTimeOffset now, bool server = false, string? keyValue = null, bool duplicate = false, bool expired = false)
    {
        using var key = RSA.Create(2048);
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(name);
        if (keyValue is not null)
        {
            subject.Add(new Oid(SyntheticKey.SubjectAttributeOid), keyValue, UniversalTagNumber.UTF8String);
            if (duplicate)
            {
                subject.Add(new Oid(SyntheticKey.SubjectAttributeOid), "synthetic-beta", UniversalTagNumber.UTF8String);
            }
        }
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature |
            (server ? X509KeyUsageFlags.KeyEncipherment : X509KeyUsageFlags.None), true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new(server ? CertificateTrust.ServerAuthentication : CertificateTrust.ClientAuthentication)
        }, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (server)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(name);
            // Aspire resolves container-to-container endpoints using this DNS name.
            san.AddDnsName($"{name}.dev.internal");
            san.AddDnsName("localhost");
            if (name == "appgw-v2")
            {
                san.AddDnsName("strict.synthetic.test");
                san.AddDnsName("pass.synthetic.test");
            }
            san.AddIpAddress(IPAddress.Loopback);
            san.AddIpAddress(IPAddress.IPv6Loopback);
            request.CertificateExtensions.Add(san.Build());
        }

        using var certificate = request.Create(issuer, now.AddDays(-1),
            expired ? now.AddMinutes(-1) : now.AddDays(1), RandomNumberGenerator.GetBytes(16));
        File.WriteAllText(Path.Combine(directory, name + ".pem"), certificate.ExportCertificatePem());
        var keyFile = Path.Combine(directory, name + ".key");
        File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
