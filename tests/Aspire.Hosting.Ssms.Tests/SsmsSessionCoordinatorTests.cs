using Aspire.Hosting.Ssms;

namespace Aspire.Hosting.Ssms.Tests;

[TestClass]
public sealed class SsmsSessionCoordinatorTests
{
    [TestMethod]
    public async Task RunAsync_TimeoutReturnsWhileBlockedWorkerRetainsLease()
    {
        var coordinator = new SsmsSessionCoordinator(TimeSpan.FromSeconds(2));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = coordinator.RunAsync(async token =>
        {
            using var registration = token.Register(() => observedCancellation.TrySetResult());
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false); // simulate uninterruptible native UIA
        }, CancellationToken.None);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var timeout = await Assert.ThrowsExactlyAsync<SsmsUiAutomationException>(() =>
                pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(SsmsFailureCode.Deadline, timeout.Code);
            await observedCancellation.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var busy = await Assert.ThrowsExactlyAsync<SsmsUiAutomationException>(() =>
                coordinator.RunAsync(_ => Task.CompletedTask, CancellationToken.None));
            Assert.AreEqual(SsmsFailureCode.Busy, busy.Code);
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitForReleasedLease(coordinator);
    }

    [TestMethod]
    public async Task RunAsync_CallerCancellationReturnsWithoutReleasingBlockedWorker()
    {
        var coordinator = new SsmsSessionCoordinator(TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = coordinator.RunAsync(async _ =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }, cancel.Token);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            // WaitAsync's cancelled task uses TaskCanceledException (an OperationCanceledException).
            await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
            var busy = await Assert.ThrowsExactlyAsync<SsmsUiAutomationException>(() =>
                coordinator.RunAsync(_ => Task.CompletedTask, CancellationToken.None));
            Assert.AreEqual(SsmsFailureCode.Busy, busy.Code);
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitForReleasedLease(coordinator);
    }

    [TestMethod]
    public async Task RunAsync_CompletedFailureDoesNotPoisonLease()
    {
        var coordinator = new SsmsSessionCoordinator(TimeSpan.FromSeconds(5));
        var exception = await Assert.ThrowsExactlyAsync<SsmsUiAutomationException>(() =>
            coordinator.RunAsync(_ => Task.FromException(new SsmsUiAutomationException("synthetic failure")), CancellationToken.None));
        Assert.AreEqual(SsmsFailureCode.Automation, exception.Code);
        await coordinator.RunAsync(_ => Task.CompletedTask, CancellationToken.None);
    }

    private static async Task WaitForReleasedLease(SsmsSessionCoordinator coordinator)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            try
            {
                await coordinator.RunAsync(_ => Task.CompletedTask, deadline.Token);
                return;
            }
            catch (SsmsUiAutomationException ex) when (ex.Code == SsmsFailureCode.Busy)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
            }
        }
    }
}
