using Aspire.Hosting.Ssms;

namespace Aspire.Hosting.Ssms.Tests;

[TestClass]
public sealed class SsmsInstallationTests
{
    [TestMethod]
    [DataRow(21, false)]
    [DataRow(22, true)]
    [DataRow(23, false)]
    public void IsSupportedMajorVersion_OnlyAcceptsExplicitlySupportedFamily(int version, bool expected) =>
        Assert.AreEqual(expected, SsmsInstallation.IsSupportedMajorVersion(version));

    [TestMethod]
    public void CreateStartInfo_UsesTrustedDirectoryAndNoShellOrAppHostEnvironment()
    {
        var path = Path.Combine(Path.GetTempPath(), "synthetic", "Ssms.exe");
        var info = SsmsProcessLauncher.CreateStartInfo(path);
        Assert.AreEqual(path, info.FileName);
        Assert.AreEqual(Path.GetDirectoryName(path), info.WorkingDirectory);
        Assert.IsFalse(info.UseShellExecute);
        CollectionAssert.AreEqual(new[] { "-nosplash" }, info.ArgumentList.ToArray());
        Assert.IsFalse(info.Environment.ContainsKey("ASPNETCORE_ENVIRONMENT"));
        Assert.IsFalse(info.Environment.ContainsKey("SQL_PASSWORD"));
    }
}
