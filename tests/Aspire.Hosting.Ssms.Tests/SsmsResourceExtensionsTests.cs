using Aspire.Hosting.Ssms;

namespace Aspire.Hosting.Ssms.Tests;

[TestClass]
public sealed class SsmsResourceExtensionsTests
{
    [TestMethod]
    public void WithSsmsCommand_RequiresDatabaseBuilder()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            SsmsResourceExtensions.WithSsmsCommand(null!));
    }
}
