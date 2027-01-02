using Aspire.Hosting.Ssms;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Aspire.Hosting.Ssms.Tests;

[TestClass]
public sealed class SsmsConnectionTests
{
    private const int Port = 14330;
    private const string Database = "synthetic-db";
    private const string User = "synthetic-user";
    private const string Password = "synthetic-password-for-test-only";

    [TestMethod]
    [DataRow("localhost", true, "tcp:127.0.0.1,14330")]
    [DataRow("localhost", false, "tcp:localhost,14330")]
    [DataRow("127.0.0.1", true, "tcp:127.0.0.1,14330")]
    [DataRow("[::1]", false, "tcp:[::1],14330")]
    [DataRow("tcp:localhost", true, "tcp:127.0.0.1,14330")]
    public void Resolve_PreservesTlsIdentityUnlessCertificateTrustIsExplicit(
        string host, bool trustServerCertificate, string expectedServer)
    {
        var result = SsmsConnectionResolver.Resolve(
            Connection(host, trustServerCertificate), Database, Port, includePassword: false);

        Assert.AreEqual(expectedServer, result.Target.ServerName);
        Assert.AreEqual(Database, result.Target.DatabaseName);
        Assert.AreEqual(User, result.Target.Login);
        Assert.AreEqual(SsmsEncryption.Mandatory, result.Target.Encryption);
        Assert.AreEqual(trustServerCertificate, result.Target.TrustServerCertificate);
        Assert.IsNull(result.Password);
        Assert.AreEqual("[redacted]", result.ToString());
    }

    [TestMethod]
    [DataRow("sql.example.invalid", 14330)]
    [DataRow("localhost", 14331)]
    [DataRow("localhost", 0)]
    public void Resolve_RejectsRemoteOrMismatchedPort(string host, int port)
    {
        var exception = Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            SsmsConnectionResolver.Resolve(Connection(host, true), Database, port, includePassword: true));

        Assert.IsFalse(exception.ToString().Contains(Password, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("Integrated Security=true")]
    [DataRow("Authentication=Active Directory Password")]
    [DataRow("Host Name In Certificate=synthetic.invalid")]
    [DataRow("Server Certificate=synthetic.pem")]
    [DataRow("Encrypt=Strict;TrustServerCertificate=True")]
    public void Resolve_RejectsUnsupportedAuthenticationOrCertificateOverrides(string extra)
    {
        var exception = Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            SsmsConnectionResolver.Resolve(Connection("localhost", true) + ";" + extra,
                Database, Port, includePassword: true));

        Assert.IsFalse(exception.ToString().Contains(Password, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("Optional")]
    [DataRow("Mandatory")]
    [DataRow("Strict")]
    public void Resolve_PreservesEncryption(string encryption)
    {
        var result = SsmsConnectionResolver.Resolve(
            Connection("localhost", false) + ";Encrypt=" + encryption, Database, Port, includePassword: false);

        Assert.AreEqual(encryption, result.Target.Encryption.ToString());
        Assert.AreEqual("tcp:localhost,14330", result.Target.ServerName);
        Assert.IsFalse(result.Target.TrustServerCertificate);
    }

    [TestMethod]
    public void Resolve_RejectsWrongDatabaseAndMissingCredential()
    {
        var connection = Connection("localhost", true);
        Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            SsmsConnectionResolver.Resolve(connection, "different-db", Port, includePassword: true));
        Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            SsmsConnectionResolver.Resolve(connection + ";Password=", Database, Port, includePassword: true));
    }

    [TestMethod]
    public void Resolve_RedactsMalformedConnectionString()
    {
        var exception = Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            SsmsConnectionResolver.Resolve(Connection("localhost", true) + ";unsupported=" + Password,
                Database, Port, includePassword: true));

        Assert.IsFalse(exception.ToString().Contains(Password, StringComparison.Ordinal));
        Assert.IsNull(exception.InnerException);
    }

    [TestMethod]
    public void Resolve_LateCredentialMustMatchTheOriginalTarget()
    {
        var first = SsmsConnectionResolver.Resolve(Connection("localhost", true), Database, Port, includePassword: false);
        var second = SsmsConnectionResolver.Resolve(Connection("localhost", true), Database, Port, includePassword: true);

        Assert.AreEqual(first.Target, second.Target);
        Assert.AreEqual(Password, second.GetPasswordFor(first.Target));
        Assert.AreEqual("[redacted]", second.ToString());
        Assert.IsFalse(second.Target.ToString().Contains(Password, StringComparison.Ordinal));

        Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            second.GetPasswordFor(first.Target with { DatabaseName = "different-db" }));
        Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            second.GetPasswordFor(first.Target with { ServerName = "tcp:127.0.0.1,14331" }));
        Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            second.GetPasswordFor(first.Target with { Login = "different-user" }));
        Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            second.GetPasswordFor(first.Target with { TrustServerCertificate = false }));
        Assert.ThrowsExactly<SsmsUiAutomationException>(() => first.GetPasswordFor(first.Target));
    }

    [TestMethod]
    public void Resolve_PasswordRotationDoesNotChangeTheTarget()
    {
        const string rotated = "synthetic-rotated-password";
        var connection = Connection("localhost", true);
        var first = SsmsConnectionResolver.Resolve(connection, Database, Port, includePassword: false);
        var second = SsmsConnectionResolver.Resolve(connection + ";Password=" + rotated,
            Database, Port, includePassword: true);

        Assert.AreEqual(first.Target, second.Target);
        Assert.AreEqual(rotated, second.GetPasswordFor(first.Target));
        Assert.IsFalse(second.ToString().Contains(rotated, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("localhost")]
    [DataRow("np:localhost")]
    [DataRow("127.0.0.1,0")]
    [DataRow("127.0.0.1,65536")]
    public void Resolve_RejectsMissingOrInvalidTcpPort(string source)
    {
        var connection = Connection("localhost", true) + ";Server=" + source;
        Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            SsmsConnectionResolver.Resolve(connection, Database, Port, includePassword: false));
    }

    [TestMethod]
    [DataRow("127.0.0.1,14330 (SQL Server 17.0 - synthetic-user)", true)]
    [DataRow("tcp:127.0.0.1,14330 (SQL Server 17.0 - synthetic-user)", true)]
    [DataRow("127.0.0.1,14331 (SQL Server 17.0 - synthetic-user)", false)]
    [DataRow("127.0.0.1,14330 (SQL Server 17.0 - different-user)", false)]
    [DataRow("127.0.0.1,14330 (SQL Server 17.0 - SYNTHETIC-USER)", false)]
    [DataRow("127.0.0.1,14330", false)]
    public void ObjectExplorerIdentity_RequiresExactEndpointAndLogin(string displayName, bool expected)
    {
        var target = SsmsConnectionResolver.Resolve(
            Connection("localhost", true), Database, Port, includePassword: false).Target;

        Assert.AreEqual(expected, target.MatchesObjectExplorerIdentity(displayName));
    }

    private static string Connection(string host, bool trustServerCertificate) =>
        $"Server={host},{Port};Database={Database};User ID={User};Password={Password};Encrypt=Mandatory;TrustServerCertificate={trustServerCertificate}";
}
