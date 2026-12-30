using System.Xml.Linq;
using Aspire.GatewaySimulators;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class SetBackendServicePolicy
{
    internal static string Parse(XElement element)
    {
        Attributes(element, "base-url");
        Empty(element);
        return Required(element, "base-url");
    }
    internal static Func<HttpContext, Task<PolicyOutcome>> CompileNamed(XElement element, GatewayOptions options,
        PolicyExpressions expressions)
    {
        Attributes(element, "backend-id");
        Empty(element);
        var raw = (string?)element.Attribute("backend-id") ?? throw new InvalidOperationException("Missing backend identifier.");
        var resolve = expressions.Text(raw);
        if (!raw.TrimStart().StartsWith("@(", StringComparison.Ordinal) &&
            !raw.TrimStart().StartsWith("@{", StringComparison.Ordinal) && !raw.Contains("{{", StringComparison.Ordinal) &&
            !options.PolicyBackends.ContainsKey(raw))
            throw new InvalidOperationException("Unknown named backend.");
        return http =>
        {
            var context = PolicyContext.Get(http);
            var id = resolve(context);
            if (!options.PolicyBackends.ContainsKey(id))
                return Task.FromResult(PolicyOutcome.Reject(context, 502, "set-backend-service", "BackendNotFound",
                    "Requested backend is not configured."));
            context.BackendId = id;
            return Task.FromResult(PolicyOutcome.Continue);
        };
    }
}
