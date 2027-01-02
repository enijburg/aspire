namespace Aspire.Hosting.Ssms;

// Narrow SSMS-specific boundary: tests exercise the real credential orchestration,
// while the desktop adapter owns UIA elements and provider-specific details.
internal interface ISsmsDesktopSession
{
    void Prepare(CancellationToken token);
    void ValidatePreparedDialog(CancellationToken token);
    void Submit(string password, CancellationToken token);
    void VerifyConnectionAndOpenQuery(CancellationToken token);
}

internal static class SsmsAutomationWorkflow
{
    internal static void Run(ISsmsDesktopSession session, Func<CancellationToken, Task<string>> getPassword, CancellationToken token)
    {
        Stage(SsmsFailureCode.Preparation, TimeSpan.FromSeconds(90),
            "Could not prepare the SSMS connection. Finish manually in SSMS.", session.Prepare, token);

        Stage(SsmsFailureCode.CredentialSubmission, TimeSpan.FromSeconds(10),
            "Could not submit SSMS credentials. Check SSMS manually.", secretToken =>
            {
                session.ValidatePreparedDialog(secretToken);
                secretToken.ThrowIfCancellationRequested();
                // Do not detach a slow secret provider: the coordinator retains the lease
                // until it returns, and the token is checked before any credential write.
                var password = getPassword(secretToken).GetAwaiter().GetResult();
                try
                {
                    secretToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(password))
                        throw new SsmsUiAutomationException("The SQL login password is unavailable.");

                    session.Submit(password, secretToken);
                }
                finally
                {
                    // Managed strings cannot be reliably erased; drop our reference promptly.
                    password = string.Empty;
                }
            }, token);

        Stage(SsmsFailureCode.QueryVerification, TimeSpan.FromSeconds(30),
            "Connect was invoked, but the SSMS connection and query identity could not be verified. Check SSMS manually.",
            session.VerifyConnectionAndOpenQuery, token);
    }

    private static void Stage(SsmsFailureCode code, TimeSpan deadline, string failureMessage,
        Action<CancellationToken> action, CancellationToken token)
    {
        using var stage = CancellationTokenSource.CreateLinkedTokenSource(token);
        stage.CancelAfter(deadline);
        try
        {
            stage.Token.ThrowIfCancellationRequested();
            action(stage.Token);
            stage.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (SsmsUiAutomationException ex)
        {
            throw ex.AtStage(code);
        }
        catch (Exception)
        {
            // Provider messages may contain sensitive details. Retain the stage, not the exception.
            throw new SsmsUiAutomationException(failureMessage, code);
        }
    }
}
