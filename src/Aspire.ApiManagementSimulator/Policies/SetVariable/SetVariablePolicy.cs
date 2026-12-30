using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class SetVariablePolicy
{
    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element, PolicyExpressions expressions)
    {
        Attributes(element, "name", "value");
        Empty(element);
        var name = Required(element, "name");
        if (!ValidateJwtPolicy.IsVariableName(name))
            throw new InvalidOperationException("Invalid variable name.");
        var value = expressions.Compile((string?)element.Attribute("value") ??
            throw new InvalidOperationException("Variable value is required."));
        return http =>
        {
            var context = PolicyContext.Get(http);
            var result = value(context);
            if (result is not (null or string or bool or int or long or double or decimal or DateTime or Guid or TimeSpan))
                throw new InvalidOperationException("Only scalar policy variables may be assigned.");
            if (context.Variables.TryGetValue(name, out var previous) && previous is PolicyHttpResponse)
                throw new InvalidOperationException("Response variables cannot be overwritten by set-variable.");
            context.AssignVariable(name, result);
            return Task.FromResult(PolicyOutcome.Continue);
        };
    }
}
