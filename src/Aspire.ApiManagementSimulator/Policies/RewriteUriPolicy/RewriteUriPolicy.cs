using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class RewriteUriPolicy
{
    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element)
    {
        Attributes(element, "template", "copy-unmatched-params");
        Empty(element);
        var path = Required(element, "template");
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) ||
            path.Contains('?') || path.Contains('{') || path.Contains('}') || path.Contains('#'))
        {
            throw new InvalidOperationException("Only a literal absolute request path is supported.");
        }
        var keepQuery = Boolean(element, "copy-unmatched-params", true);
        return context =>
        {
            context.Request.Path = new PathString(path);
            if (!keepQuery)
            {
                context.Request.QueryString = QueryString.Empty;
            }
            return Task.FromResult(PolicyOutcome.Continue);
        };
    }
}
