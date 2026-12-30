using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Aspire.GatewaySimulators;
using GatewaySimulation.AppHost;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class CertificateTests
{
    [TestMethod]
    public void ServerCertificates_MatchAspireContainerAndHostAddresses()
    {
        using var certificates = TestCertificates.Create();
        var resourceNames = new[] { "appgw", "apim", "backend" };

        foreach (var name in resourceNames)
        {
            using var certificate = X509CertificateLoader.LoadCertificateFromFile(
                Path.Combine(certificates.RootDirectory, name + ".pem"));

            Assert.IsTrue(certificate.MatchesHostname($"{name}.dev.internal", allowWildcards: false, allowCommonName: false));
            Assert.IsTrue(certificate.MatchesHostname(name, allowWildcards: false, allowCommonName: false));
            Assert.IsTrue(certificate.MatchesHostname("localhost", allowWildcards: false, allowCommonName: false));

            foreach (var other in resourceNames.Where(other => other != name))
            {
                Assert.IsFalse(certificate.MatchesHostname($"{other}.dev.internal", allowWildcards: false, allowCommonName: false));
            }
        }
    }

    [TestMethod]
    public void SyntheticIdentityAndCertificateTrust_AreValidatedIndependently()
    {
        using var certificates = TestCertificates.Create();
        X509Certificate2 Certificate(string name) =>
            X509CertificateLoader.LoadCertificateFromFile(Path.Combine(certificates.RootDirectory, name + ".pem"));

        using var alpha = Certificate("alpha");
        using var duplicate = Certificate("duplicate-key");
        using var missing = Certificate("missing-key");
        using var invalid = Certificate("invalid-key");
        using var expired = Certificate("expired");
        using var untrusted = Certificate("untrusted");
        using var server = Certificate("apim");
        using var clientCa = Certificate("client-ca");
        using var serverCa = Certificate("server-ca");
        var clientRoots = new X509Certificate2Collection { clientCa };
        var serverRoots = new X509Certificate2Collection { serverCa };

        Assert.AreEqual("synthetic-alpha", SyntheticKey.Read(alpha));
        Assert.IsNull(SyntheticKey.Read(duplicate));
        Assert.IsNull(SyntheticKey.Read(missing));
        Assert.IsNull(SyntheticKey.Read(invalid));
        Assert.IsTrue(CertificateTrust.Validate(alpha, null, clientRoots, CertificateTrust.ClientAuthentication));
        Assert.IsFalse(CertificateTrust.Validate(expired, null, clientRoots, CertificateTrust.ClientAuthentication));
        Assert.IsFalse(CertificateTrust.Validate(untrusted, null, clientRoots, CertificateTrust.ClientAuthentication));
        Assert.IsFalse(CertificateTrust.Validate(alpha, null, clientRoots, CertificateTrust.ServerAuthentication));
        Assert.IsTrue(CertificateTrust.ValidateServer(server, null, SslPolicyErrors.RemoteCertificateChainErrors, serverRoots));
        Assert.IsFalse(CertificateTrust.ValidateServer(server, null, SslPolicyErrors.RemoteCertificateNameMismatch, serverRoots));
    }
}
