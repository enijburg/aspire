using Aspire.Hosting.Ssms;

namespace Aspire.Hosting.Ssms.Tests;

[TestClass]
public sealed class SsmsAutomationWorkflowTests
{
    private const string Secret = "synthetic-test-secret";

    [TestMethod]
    public void Run_PreparesAndVerifiesBeforeRetrievingSecret_SubmitsOnceThenVerifiesQuery()
    {
        var session = new FakeSession();
        SsmsAutomationWorkflow.Run(session, _ =>
        {
            session.Events.Add("secret");
            return Task.FromResult(Secret);
        }, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "prepare", "validate", "secret", "submit", "verify" }, session.Events.ToArray());
        Assert.AreEqual(1, session.Submissions);
    }

    [TestMethod]
    [DataRow("prepare", "Preparation")]
    [DataRow("validate", "CredentialSubmission")]
    [DataRow("submit", "CredentialSubmission")]
    [DataRow("verify", "QueryVerification")]
    public void Run_MapsProviderFailuresToSafeStageWithoutRetry(string failAt, string expectedCode)
    {
        var session = new FakeSession { FailAt = failAt };
        var exception = Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            SsmsAutomationWorkflow.Run(session, _ =>
            {
                session.Events.Add("secret");
                return Task.FromResult(Secret);
            }, CancellationToken.None));

        Assert.AreEqual(expectedCode, exception.Code.ToString());
        Assert.IsFalse(exception.ToString().Contains(Secret, StringComparison.Ordinal));
        Assert.IsNull(exception.InnerException);
        Assert.AreEqual(failAt, session.Events[^1]);
        Assert.AreEqual(failAt is "submit" or "verify" ? 1 : 0, session.Submissions);
        if (failAt is "prepare" or "validate")
            Assert.IsFalse(session.Events.Contains("secret"));
    }

    [TestMethod]
    public void Run_CancellationDuringSecretResolutionPreventsSubmission()
    {
        var session = new FakeSession();
        using var cancel = new CancellationTokenSource();

        Assert.Throws<OperationCanceledException>(() =>
            SsmsAutomationWorkflow.Run(session, _ =>
            {
                cancel.Cancel();
                return Task.FromResult(Secret);
            }, cancel.Token));

        Assert.AreEqual(0, session.Submissions);
        Assert.IsFalse(session.Events.Contains("verify"));
    }

    [TestMethod]
    public void Run_EmptySecretFailsBeforeSubmission()
    {
        var session = new FakeSession();
        var exception = Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            SsmsAutomationWorkflow.Run(session, _ => Task.FromResult(string.Empty), CancellationToken.None));

        Assert.AreEqual(SsmsFailureCode.CredentialSubmission, exception.Code);
        Assert.AreEqual(0, session.Submissions);
        Assert.IsFalse(session.Events.Contains("verify"));
    }

    [TestMethod]
    public void Run_LateSecretProviderFailureIsRedacted()
    {
        var session = new FakeSession();
        var exception = Assert.ThrowsExactly<SsmsUiAutomationException>(() =>
            SsmsAutomationWorkflow.Run(session, _ => Task.FromException<string>(new InvalidOperationException(Secret)),
                CancellationToken.None));

        Assert.AreEqual(SsmsFailureCode.CredentialSubmission, exception.Code);
        Assert.AreEqual(0, session.Submissions);
        Assert.IsFalse(exception.ToString().Contains(Secret, StringComparison.Ordinal));
    }

    private sealed class FakeSession : ISsmsDesktopSession
    {
        internal List<string> Events { get; } = [];
        internal string? FailAt { get; init; }
        internal int Submissions { get; private set; }

        public void Prepare(CancellationToken token) => Step("prepare", token);
        public void ValidatePreparedDialog(CancellationToken token) => Step("validate", token);
        public void VerifyConnectionAndOpenQuery(CancellationToken token) => Step("verify", token);

        public void Submit(string password, CancellationToken token)
        {
            Assert.AreEqual(Secret, password);
            Submissions++;
            Step("submit", token);
        }

        private void Step(string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Events.Add(name);
            if (name == FailAt)
                throw new InvalidOperationException(Secret);
        }
    }
}
