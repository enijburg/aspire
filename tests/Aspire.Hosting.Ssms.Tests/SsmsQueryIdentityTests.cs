using Aspire.Hosting.Ssms;

namespace Aspire.Hosting.Ssms.Tests;

[TestClass]
public sealed class SsmsQueryIdentityTests
{
    private static readonly SsmsConnectionTarget _target =
        new("tcp:127.0.0.1,14330", "synthetic-db", "synthetic-user", SsmsEncryption.Mandatory, true);

    [TestMethod]
    [DataRow("SQLQuery1.sql - 127.0.0.1,14330.synthetic-db (synthetic-user (52))")]
    [DataRow("SQLQuery9.sql - tcp:127.0.0.1,14330.synthetic-db (synthetic-user (52))*")]
    public void Read_RequiresFullEditorConnectionIdentity(string title)
    {
        Assert.AreEqual(new SsmsQueryIdentity("synthetic-db", 52), SsmsQueryIdentity.Read(title, _target));
    }

    [TestMethod]
    [DataRow("SQLQuery1.sql")]
    [DataRow("SQLQuery1.sql - ...synthetic-db (synthetic-user (52))")]
    [DataRow("SQLQuery1.sql - 127.0.0.1,14331.synthetic-db (synthetic-user (52))")]
    [DataRow("SQLQuery1.sql - 127.0.0.1,14330.synthetic-db (different-user (52))")]
    [DataRow("SQLQuery1.sql - 127.0.0.1,14330.synthetic-db (SYNTHETIC-USER (52))")]
    [DataRow("SQLQuery1.sql - 127.0.0.1,14330.synthetic-db (synthetic-user)")]
    [DataRow("SQLQuery1.sql - 127.0.0.1,14330.synthetic-db (synthetic-user ())")]
    [DataRow("SQLQuery1.sql - 127.0.0.1,14330.synthetic-db (synthetic-user (0))")]
    [DataRow("SQLQuery1.sql - 127.0.0.1,14330.synthetic-db (synthetic-user (bad))")]
    [DataRow("SQLQuery1.sql - 127.0.0.1,14330.synthetic-db (synthetic-user (52)) other")]
    public void Read_RejectsWrongOrIncompleteEditorIdentity(string title)
    {
        Assert.IsNull(SsmsQueryIdentity.Read(title, _target));
    }

    [TestMethod]
    public void Read_ExposesActualDatabaseAndSessionForIndependentVerification()
    {
        var wrong = SsmsQueryIdentity.Read("SQLQuery1.sql - 127.0.0.1,14330.other.db (synthetic-user (52))", _target);
        var reconnected = SsmsQueryIdentity.Read("SQLQuery1.sql - 127.0.0.1,14330.synthetic-db (synthetic-user (53))", _target);

        Assert.AreEqual(new SsmsQueryIdentity("other.db", 52), wrong);
        Assert.AreEqual(new SsmsQueryIdentity("synthetic-db", 53), reconnected);
        Assert.AreNotEqual(new SsmsQueryIdentity("synthetic-db", 52), wrong);
        Assert.AreNotEqual(new SsmsQueryIdentity("synthetic-db", 52), reconnected);
    }
}
