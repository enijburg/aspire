using System.Runtime.Versioning;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Ssms;

[SupportedOSPlatform("windows")]
internal static class SsmsCommand
{
    private static readonly SemaphoreSlim _commandLease = new(1, 1);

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
        var cancellationToken = lifetime.Token;
        var acquired = false;
        try
        {
            acquired = await _commandLease.WaitAsync(0, cancellationToken).ConfigureAwait(false);
            if (!acquired)
                return CommandResults.Failure("Another Open in SSMS command is already running.");

            var installation = SsmsInstallation.Resolve(ssmsPath);
            var initial = await ResolveAsync(resource, includePassword: false, cancellationToken).ConfigureAwait(false);
            var target = initial.Target;
            await SsmsPasswordUiAutomation.OpenAsync(installation, target, async token =>
            {
                // Re-resolve only once the launched SSMS dialog is verified and ready.
                var current = await ResolveAsync(resource, includePassword: true, token).ConfigureAwait(false);
                return current.GetPasswordFor(target);
            }, cancellationToken).ConfigureAwait(false);

            _logConnected(logger, null);
            return CommandResults.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CommandResults.Failure("SSMS automation cancelled. If Connect was invoked, the connection may still complete.");
        }
        catch (SsmsUiAutomationException ex)
        {
            _logFailed(logger, null);
            return CommandResults.Failure(ex.Message);
        }
        catch (Exception)
        {
            // Never log provider exceptions, connection strings or credential objects.
            _logFailed(logger, null);
            return CommandResults.Failure("Could not prepare or automate SSMS. Check the local AppHost and SSMS installation.");
        }
        finally
        {
            if (acquired)
                _commandLease.Release();
        }
    }

    private static async Task<ResolvedSsmsConnection> ResolveAsync(
        SqlServerDatabaseResource resource, bool includePassword, CancellationToken cancellationToken)
    {
        var endpoint = resource.Parent.PrimaryEndpoint;
        if (!endpoint.IsAllocated)
            throw new SsmsUiAutomationException("The SQL Server endpoint has not been allocated.");

        var connectionString = await ((IResourceWithConnectionString)resource)
            .GetConnectionStringAsync(cancellationToken).ConfigureAwait(false);
        if (!endpoint.IsAllocated)
            throw new SsmsUiAutomationException("The SQL Server endpoint is no longer allocated.");

        return SsmsConnectionResolver.Resolve(connectionString, resource.DatabaseName, endpoint.Port, includePassword);
    }

    private static readonly Action<ILogger, Exception?> _logConnected =
        LoggerMessage.Define(LogLevel.Information, new EventId(0), "SQL Server connection and requested query database verified in SSMS.");

    private static readonly Action<ILogger, Exception?> _logFailed =
        LoggerMessage.Define(LogLevel.Error, new EventId(0), "Could not connect to SQL Server in SSMS.");
}
