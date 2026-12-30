using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class CheckHeaderPolicy
{
    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element)
    {
        Attributes(element, "name", "failed-check-httpcode", "failed-check-error-message", "ignore-case");
        var name = Header(element);
        var values = Values(element);
        var code = Status(element, "failed-check-httpcode", 403);
        var message = Literal((string?)element.Attribute("failed-check-error-message") ?? "");
        var comparison = Boolean(element, "ignore-case", false)
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return context =>
        {
            var supplied = context.Request.Headers[name];
            if (supplied.Count > 0 && (values.Length == 0 ||
                supplied.Any(value => values.Any(expected => string.Equals(expected, value, comparison)))))
            {
                return Task.FromResult(PolicyOutcome.Continue);
            }
            return Task.FromResult(PolicyOutcome.Reject(PolicyContext.Get(context), code, "check-header",
                supplied.Count == 0 ? "HeaderNotFound" : "HeaderValueNotAllowed", "Required header validation failed.", message));
        };
    }
}
