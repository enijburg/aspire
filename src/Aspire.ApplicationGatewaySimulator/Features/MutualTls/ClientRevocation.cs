using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;

namespace Aspire.ApplicationGatewaySimulator.Features.MutualTls;

internal sealed class ClientRevocation(IEnumerable<string> fingerprints)
{
    private readonly HashSet<string> _revoked = new(fingerprints, StringComparer.OrdinalIgnoreCase);

    internal static void Validate(string[] fingerprints, ClientAuthentication mode)
    {
        if (fingerprints.Length != 0 && mode != ClientAuthentication.Strict)
            throw new InvalidOperationException("Simulated revocation requires strict certificate authentication.");
        if (fingerprints.Any(value => value.Length != 64 || !value.All(Uri.IsHexDigit)))
            throw new InvalidOperationException("Revocation fingerprints must be 64 hexadecimal SHA-256 characters.");
    }

    internal bool IsRevoked(X509Certificate2 certificate) =>
        _revoked.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA256));
}
