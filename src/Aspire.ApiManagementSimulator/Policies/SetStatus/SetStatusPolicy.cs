using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class SetStatusPolicy
{
    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element)
    {
        Attributes(element, "code", "reason");
        Empty(element);
        var code = Required(element, "code");
        if (!int.TryParse(code, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out var status) || status is < 200 or > 599)
            throw new InvalidOperationException("Invalid response status.");
        // HTTP/2 has no reason phrase. Validate but do not attempt to forward a custom reason.
        if (element.Attribute("reason") is { } reason) Literal(reason.Value);
        return http => { http.Response.StatusCode = status; return Task.FromResult(PolicyOutcome.Continue); };
    }
}
