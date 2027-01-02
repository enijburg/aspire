using System.Runtime.Versioning;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Ssms;

[SupportedOSPlatform("windows")]
internal static class OpenSsmsHandler
{
    private static readonly SsmsSessionCoordinator _coordinator = new(TimeSpan.FromSeconds(150));

    internal static IResourceBuilder<SqlServerDatabaseResource> Register(
        IResourceBuilder<SqlServerDatabaseResource> builder, string? ssmsPath)
    {
        var resource = builder.Resource;
        return builder.WithCommand("open-ssms", "Open in SSMS",
            context => ExecuteAsync(resource, ssmsPath, context),
            new CommandOptions
            {
                Description = "Connect SSMS to this local SQL database and open a query editor.",
                IconName = "DatabaseMultiple",
                UpdateState = context =>
                    !resource.Parent.PrimaryEndpoint.IsAllocated
                    || context.ResourceSnapshot.State?.Text != KnownResourceStates.Running
                        ? ResourceCommandState.Disabled
                        : ResourceCommandState.Enabled
            });
    }

    private static async Task<ExecuteCommandResult> ExecuteAsync(
        SqlServerDatabaseResource resource, string? ssmsPath, ExecuteCommandContext context)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
            return CommandResults.Failure("Open in SSMS requires an interactive Windows AppHost.");

        var logger = context.Services.GetRequiredService<ResourceLoggerService>().GetLogger(resource);
        var stopping = context.Services.GetService<IHostApplicationLifetime>()?.ApplicationStopping
            ?? CancellationToken.None;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, stopping);
        try
        {
            await _coordinator.RunAsync(async token =>
            {
                var installation = SsmsInstallation.Resolve(ssmsPath);
                var target = (await ResolveAsync(resource, false, token).ConfigureAwait(false)).Target;
                await SsmsDesktopSession.OpenAsync(installation, target, async secretToken =>
                {
                    var current = await ResolveAsync(resource, true, secretToken).ConfigureAwait(false);
                    return current.GetPasswordFor(target);
                }, token).ConfigureAwait(false);
            }, lifetime.Token).ConfigureAwait(false);

            _logConnected(logger, null);
            return CommandResults.Success();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            _logFailed(logger, SsmsFailureCode.Cancelled, null);
            return CommandResults.Failure("SSMS automation cancelled. If Connect was invoked, the connection may still complete.");
        }
        catch (SsmsUiAutomationException ex)
        {
            _logFailed(logger, ex.Code, null);
            return CommandResults.Failure($"[{ex.Code}] {ex.Message}");
        }
        catch (Exception)
        {
            _logFailed(logger, SsmsFailureCode.Unexpected, null);
            return CommandResults.Failure("[Unexpected] Could not prepare or automate SSMS. Check the local AppHost and SSMS installation.");
        }
    }

    private static async Task<ResolvedSsmsConnection> ResolveAsync(
        SqlServerDatabaseResource resource, bool includePassword, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var endpoint = resource.Parent.PrimaryEndpoint;
            if (!endpoint.IsAllocated)
                throw new SsmsUiAutomationException("The SQL Server endpoint has not been allocated.");

            var connectionString = await ((IResourceWithConnectionString)resource)
                .GetConnectionStringAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!endpoint.IsAllocated)
                throw new SsmsUiAutomationException("The SQL Server endpoint is no longer allocated.");

            return SsmsConnectionResolver.Resolve(connectionString, resource.DatabaseName, endpoint.Port, includePassword);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SsmsUiAutomationException ex)
        {
            throw ex.AtStage(SsmsFailureCode.Connection);
        }
        catch (Exception)
        {
            throw new SsmsUiAutomationException("Could not retrieve the SQL database connection settings.", SsmsFailureCode.Connection);
        }
    }

    private static readonly Action<ILogger, Exception?> _logConnected =
        LoggerMessage.Define(LogLevel.Information, new EventId(0), "SQL Server connection and requested query identity verified in SSMS.");

    private static readonly Action<ILogger, SsmsFailureCode, Exception?> _logFailed =
        LoggerMessage.Define<SsmsFailureCode>(LogLevel.Error, new EventId(1), "SSMS command failed ({FailureCode}).");
}
