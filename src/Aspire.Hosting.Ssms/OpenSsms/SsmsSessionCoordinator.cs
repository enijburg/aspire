namespace Aspire.Hosting.Ssms;

/// <summary>One operation at a time; a timed-out native provider retains its lease until it exits.</summary>
internal sealed class SsmsSessionCoordinator(TimeSpan deadline)
{
    private int _active;

    internal async Task RunAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            throw new SsmsUiAutomationException("Another SSMS automation session is active or still winding down.", SsmsFailureCode.Busy);

        var stop = new CancellationTokenSource();
        // Even a synchronous provider call before its first await must not block the caller.
        var worker = Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            stop.Token.ThrowIfCancellationRequested();
            await operation(stop.Token).ConfigureAwait(false);
        });

        try
        {
            await worker.WaitAsync(deadline, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (TimeoutException)
        {
            throw new SsmsUiAutomationException(
                "SSMS automation timed out. Check SSMS manually; new commands remain blocked until the previous operation exits.",
                SsmsFailureCode.Deadline);
        }
        finally
        {
            // Do not await cancelling callbacks or the underlying native operation on the
            // dashboard request. The worker keeps exclusive ownership until both finish.
            var cancellation = worker.IsCompleted ? Task.CompletedTask : stop.CancelAsync();
            _ = DrainAsync(worker, cancellation, stop);
        }
    }

    private async Task DrainAsync(Task worker, Task cancellation, CancellationTokenSource stop)
    {
        try
        {
            await Task.WhenAll(worker, cancellation).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Observe late failures without revealing provider or credential contents.
        }
        finally
        {
            stop.Dispose();
            Volatile.Write(ref _active, 0);
        }
    }
}
