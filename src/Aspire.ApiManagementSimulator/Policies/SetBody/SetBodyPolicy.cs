using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class SetBodyPolicy
{
    internal static Func<PolicyContext, string> CompileText(XElement element, PolicyExpressions expressions)
    {
        Attributes(element);
        if (element.HasElements) throw new InvalidOperationException("Unexpected set-body content.");
        return expressions.Text(element.Value);
    }

    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element, PolicyExpressions expressions, bool response)
    {
        var evaluate = CompileText(element, expressions);
        return async http =>
        {
            var context = PolicyContext.Get(http);
            var value = evaluate(context);
            if (response) await context.SetResponseBodyAsync(value);
            else context.SetRequestBody(value);
            return PolicyOutcome.Continue;
        };
    }
}
