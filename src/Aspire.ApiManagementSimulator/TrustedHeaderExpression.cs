using System.Text.RegularExpressions;
using Aspire.GatewaySimulators;

namespace Aspire.ApiManagementSimulator;

// Shared, narrow APIM expression support for reading the authenticated ingress identity.
internal static class TrustedHeaderExpression
{
    internal static Func<HttpContext, string?>? Compile(string expression, string? protectedHeader)
    {
        var header = Regex.Match(expression,
            """\A@\(context\.Request\.Headers\.GetValueOrDefault\("([^"]+)",\s*""\)\)\z""",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        if (!header.Success)
        {
            return null;
        }

        var name = header.Groups[1].Value;
        if (!string.Equals(name, protectedHeader, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only the authenticated synthetic key header may be read by policy expressions.");
        }

        return context =>
        {
            var values = context.Request.Headers[name];
            return values.Count == 1 && SyntheticKey.IsValid(values[0]) ? values[0] : null;
        };
    }
}
