using System.Globalization;

namespace Aspire.Hosting.Ssms;

// SSMS 22's full English query caption, not the Object Explorer selection or a database-only toolbar value.
// An abbreviated/unknown caption is not evidence of a connected query.
internal sealed record SsmsQueryIdentity(string DatabaseName, int SessionId)
{
    internal static SsmsQueryIdentity? Read(string caption, SsmsConnectionTarget target)
    {
        const string prefix = "SQLQuery";
        const string separator = ".sql - ";
        var boundary = caption.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
        if (!caption.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || boundary <= prefix.Length
            || !int.TryParse(caption.AsSpan(prefix.Length, boundary - prefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out var queryNumber)
            || queryNumber < 1)
            return null;

        var identity = caption[(boundary + separator.Length)..];
        if (identity.EndsWith('*'))
            identity = identity[..^1];

        var endpoint = target.ServerName.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)
            ? target.ServerName[4..] : target.ServerName;
        if (identity.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            identity = identity[4..];

        var endpointPrefix = endpoint + ".";
        if (!identity.StartsWith(endpointPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var loginMarker = $" ({target.Login} (";
        var loginBoundary = identity.LastIndexOf(loginMarker, StringComparison.Ordinal);
        if (loginBoundary <= endpointPrefix.Length || !identity.EndsWith("))", StringComparison.Ordinal))
            return null;

        var sessionStart = loginBoundary + loginMarker.Length;
        var sessionLength = identity.Length - sessionStart - 2;
        if (sessionLength <= 0)
            return null;

        var session = identity.AsSpan(sessionStart, sessionLength);
        if (!int.TryParse(session, NumberStyles.None, CultureInfo.InvariantCulture, out var sessionId) || sessionId <= 0)
            return null;

        var database = identity[endpointPrefix.Length..loginBoundary];
        return new SsmsQueryIdentity(database, sessionId);
    }
}
