using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Ssms;

/// <summary>Provides the local-development Open in SSMS command for SQL database resources.</summary>
public static class SsmsResourceExtensions
{
    /// <summary>
    /// Adds a dashboard command that opens SSMS and connects to the selected local SQL database.
    /// The command is omitted in publish mode, on noninteractive hosts and in the portable target.
    /// Use the Windows target of this package for interactive automation.
    /// </summary>
    /// <param name="builder">The SQL Server database resource builder.</param>
    /// <param name="ssmsPath">Optional absolute path to a developer-trusted SSMS 22 or later installation.</param>
    /// <returns>The database resource builder, for chaining.</returns>
    public static IResourceBuilder<SqlServerDatabaseResource> WithSsmsCommand(
        this IResourceBuilder<SqlServerDatabaseResource> builder, string? ssmsPath = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

#if WINDOWS
        if (!builder.ApplicationBuilder.ExecutionContext.IsPublishMode
            && OperatingSystem.IsWindows()
            && Environment.UserInteractive)
            return SsmsCommand.Register(builder, ssmsPath);
#endif

        return builder;
    }
}

