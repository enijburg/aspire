using System.Runtime.Versioning;

namespace Aspire.Hosting.Ssms;

[SupportedOSPlatform("windows")]
internal static class SsmsDesktopSession
{
    // All UIA elements and provider calls stay on a dedicated MTA thread.
    internal static Task OpenAsync(string ssmsPath, SsmsConnectionTarget target,
        Func<CancellationToken, Task<string>> getPassword, CancellationToken token)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Run(ssmsPath, target, getPassword, token);
                completion.TrySetResult();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                completion.TrySetCanceled(token);
            }
            catch (SsmsUiAutomationException ex)
            {
                completion.TrySetException(ex);
            }
            catch (Exception)
            {
                completion.TrySetException(new SsmsUiAutomationException(
                    "SSMS automation could not start or finish. Check SSMS manually.", SsmsFailureCode.Preparation));
            }
        })
        {
            IsBackground = true,
            Name = "SSMS UI Automation"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return completion.Task;
    }

    private static void Run(string ssmsPath, SsmsConnectionTarget target,
        Func<CancellationToken, Task<string>> getPassword, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Session-scoped cross-AppHost lease; held until native work and cleanup exit.
        using var lease = new Mutex(false, @"Local\Aspire.SsmsUiAutomation");
        var acquired = false;
        try
        {
            try
            {
                acquired = lease.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
                throw new SsmsUiAutomationException("Another SSMS automation session is active.", SsmsFailureCode.Busy);

            using var process = SsmsProcessLauncher.Start(ssmsPath, token);
            var ui = new WindowsUiAutomation(process);
            using var dialog = new SsmsConnectionDialog(ui, target);
            var query = new SsmsQueryVerifier(ui, dialog, target);
            SsmsAutomationWorkflow.Run(new Session(dialog, query), getPassword, token);
            // Dispose the process handle, never terminate SSMS.
        }
        finally
        {
            if (acquired)
                lease.ReleaseMutex();
        }
    }

    private sealed class Session(SsmsConnectionDialog dialog, SsmsQueryVerifier query) : ISsmsDesktopSession
    {
        public void Prepare(CancellationToken token) => dialog.Prepare(token);
        public void ValidatePreparedDialog(CancellationToken token) => dialog.ValidatePreparedDialog(token);
        public void Submit(string password, CancellationToken token) => dialog.Submit(password, token);
        public void VerifyConnectionAndOpenQuery(CancellationToken token) => query.VerifyConnectionAndOpenQuery(token);
    }
}
