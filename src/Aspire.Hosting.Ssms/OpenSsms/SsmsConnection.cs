using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Aspire.Hosting.Ssms;

internal enum SsmsEncryption
{
    Optional,
    Mandatory,
    Strict
}

// This record intentionally contains no credential material.
internal sealed record SsmsConnectionTarget(
    string ServerName,
    string DatabaseName,
    string Login,
    SsmsEncryption Encryption,
    bool TrustServerCertificate)
{
    internal bool MatchesEndpoint(string actual) =>
        string.Equals(WithoutTcpPrefix(actual), WithoutTcpPrefix(ServerName), StringComparison.OrdinalIgnoreCase);

    internal bool MatchesObjectExplorerIdentity(string name)
    {
        var separator = name.IndexOf(" (", StringComparison.Ordinal);
        return separator > 0
            && MatchesEndpoint(name[..separator])
            && name.EndsWith($" - {Login})", StringComparison.Ordinal);
    }

    private static string WithoutTcpPrefix(string endpoint) =>
        endpoint.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) ? endpoint[4..] : endpoint;
}

internal sealed class SsmsUiAutomationException(
    string message, SsmsFailureCode code = SsmsFailureCode.Automation) : InvalidOperationException(message)
{
    internal SsmsFailureCode Code { get; } = code;

    internal SsmsUiAutomationException AtStage(SsmsFailureCode stage) =>
        Code == SsmsFailureCode.Automation ? new SsmsUiAutomationException(Message, stage) : this;
}

internal sealed class ResolvedSsmsConnection(SsmsConnectionTarget target, string? password)
{
    internal SsmsConnectionTarget Target { get; } = target;

    internal string? Password { get; } = password;

    internal string GetPasswordFor(SsmsConnectionTarget expected)
    {
        if (Target != expected)
            throw new SsmsUiAutomationException("The Aspire SQL connection settings changed. Invoke Open in SSMS again.");

        return Password ?? throw new SsmsUiAutomationException("The SQL login password is unavailable.");
    }

    public override string ToString() => "[redacted]";
}

internal static class SsmsConnectionResolver
{
    internal static ResolvedSsmsConnection Resolve(
        string? connectionString, string databaseName, int publishedPort, bool includePassword)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new SsmsUiAutomationException("Could not retrieve the SQL database connection string.");

        SqlConnectionStringBuilder connection;
        try
        {
            connection = new SqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            // Provider parse errors can contain credential material.
            throw new SsmsUiAutomationException("The SQL database connection string is invalid or unsupported.");
        }

        if (connection.IntegratedSecurity
            || connection.Authentication is not (SqlAuthenticationMethod.NotSpecified or SqlAuthenticationMethod.SqlPassword)
            || string.IsNullOrWhiteSpace(connection.UserID)
            || string.IsNullOrEmpty(connection.Password))
            throw new SsmsUiAutomationException("Open in SSMS currently supports SQL Server authentication only.");

        if (!string.Equals(connection.InitialCatalog, databaseName, StringComparison.Ordinal))
            throw new SsmsUiAutomationException("The connection string does not identify the selected Aspire database.");

        var source = connection.DataSource;
        if (source.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            source = source[4..];

        var separator = source.LastIndexOf(',');
        if (separator <= 0
            || !int.TryParse(source.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535
            || publishedPort != port)
            throw new SsmsUiAutomationException("The SQL endpoint must use the current Aspire published TCP port.");

        var host = source[..separator];
        if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && !host.Equals("127.0.0.1", StringComparison.Ordinal)
            && !host.Equals("[::1]", StringComparison.Ordinal)
            && !host.Equals("::1", StringComparison.Ordinal))
            throw new SsmsUiAutomationException("Only local loopback SQL endpoints are supported.");

        var encryption = connection.Encrypt.ToString() switch
        {
            "Optional" or "False" => SsmsEncryption.Optional,
            "Mandatory" or "True" => SsmsEncryption.Mandatory,
            "Strict" => SsmsEncryption.Strict,
            _ => throw new SsmsUiAutomationException("The SQL encryption policy is unsupported.")
        };

        // These certificate overrides require independently verified SSMS controls.
        if (!string.IsNullOrEmpty(connection.HostNameInCertificate)
            || !string.IsNullOrEmpty(connection.ServerCertificate))
            throw new SsmsUiAutomationException("Custom SQL certificate identity or pinning is not supported.");

        if (encryption == SsmsEncryption.Strict && connection.TrustServerCertificate)
            throw new SsmsUiAutomationException("Strict SQL encryption cannot be combined with trusting an unverified certificate.");

        // Prefer IPv4 for the local Aspire SQL proxy only when certificate
        // validation is explicitly disabled. Otherwise retain the TLS identity.
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && connection.TrustServerCertificate
            && encryption != SsmsEncryption.Strict)
            host = "127.0.0.1";

        var target = new SsmsConnectionTarget(
            $"tcp:{host},{port.ToString(CultureInfo.InvariantCulture)}",
            connection.InitialCatalog,
            connection.UserID,
            encryption,
            connection.TrustServerCertificate);

        return new ResolvedSsmsConnection(target, includePassword ? connection.Password : null);
    }
}
