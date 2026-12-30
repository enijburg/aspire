using System.Globalization;
using System.Xml.Linq;
using Aspire.GatewaySimulators;

namespace Aspire.ApiManagementSimulator;

internal static class PolicySyntax
{
    internal static bool ForbiddenHeader(string name) =>
        name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
        new[] { "Host", "Connection", "Content-Length", "Transfer-Encoding", "Upgrade", "Trailer", "TE", "Forwarded", "Proxy-Authorization" }
            .Contains(name, StringComparer.OrdinalIgnoreCase);

    internal static string Header(XElement element)
    {
        var name = Required(element, "name");
        return SyntheticKey.IsHeaderName(name)
            ? name : throw new InvalidOperationException("Invalid policy header name.");
    }

    internal static string[] Values(XElement element) =>
        ValueTexts(element).Select(Literal).ToArray();

    internal static string[] ValueTexts(XElement element)
    {
        if (element.Elements().Any(child => child.Name != "value" || child.HasAttributes || child.HasElements))
        {
            throw new InvalidOperationException("Expected value elements.");
        }
        return element.Elements("value").Select(child => child.Value).ToArray();
    }

    internal static string Literal(string value)
    {
        if (value.Contains("@(", StringComparison.Ordinal) || value.Contains("@{", StringComparison.Ordinal) ||
            value.Any(char.IsControl))
        {
            throw new InvalidOperationException("Policy expressions and control characters are not supported.");
        }
        return value;
    }

    internal static string Required(XElement element, string name) =>
        Literal((string?)element.Attribute(name) ??
            throw new InvalidOperationException("Missing required policy attribute: " + name));

    internal static bool Boolean(XElement element, string name, bool fallback) =>
        element.Attribute(name) is not { } attribute ? fallback :
        bool.TryParse(attribute.Value, out var value) ? value :
        throw new InvalidOperationException("Invalid policy boolean attribute.");

    internal static int Status(XElement element, string name, int fallback)
    {
        if (element.Attribute(name) is not { } attribute)
        {
            return fallback is >= 400 and <= 599
                ? fallback : throw new InvalidOperationException("Missing required status.");
        }
        if (!int.TryParse(attribute.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ||
            code is < 400 or > 599)
        {
            throw new InvalidOperationException("Only error response statuses are supported.");
        }
        return code;
    }

    internal static void Attributes(XElement element, params string[] allowed)
    {
        if (element.Attributes().Any(attribute => attribute.Name.Namespace != XNamespace.None ||
            !allowed.Contains(attribute.Name.LocalName, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException("Unsupported policy attribute.");
        }
    }

    internal static bool HasNonWhitespaceText(XElement element) =>
        element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));

    internal static void Empty(XElement element)
    {
        if (element.HasElements || !string.IsNullOrWhiteSpace(element.Value))
        {
            throw new InvalidOperationException("Unexpected policy element content.");
        }
    }
}
