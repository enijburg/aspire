using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class AuthenticationManagedIdentityPolicy
{
    internal static Func<PolicyContext, string?> CompileToken(XElement element, PolicyExpressions expressions, bool configured)
    {
        Attributes(element, "resource", "output-token-variable-name", "ignore-error");
        Empty(element);
        if (!configured) throw new InvalidOperationException("Simulated managed identity is not configured.");
        var audience = expressions.Text((string?)element.Attribute("resource") ??
            throw new InvalidOperationException("Managed identity resource is required."));
        var name = (string?)element.Attribute("output-token-variable-name");
        if (name is not null && !ValidateJwtPolicy.IsVariableName(name))
            throw new InvalidOperationException("Invalid managed identity variable name.");
        var ignore = Boolean(element, "ignore-error", false);
        return context =>
        {
            string token;
            try
            {
                token = (context.Services ?? throw new InvalidOperationException("Missing policy services.")).GetToken(audience(context));
            }
            catch (InvalidOperationException) when (ignore)
            {
                if (name is not null) context.AssignVariable(name, null);
                return null;
            }
            if (name is not null)
            {
                context.AssignVariable(name, token);
                return null;
            }
            return "Bearer " + token;
        };
    }

    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element, PolicyExpressions expressions, bool configured)
    {
        var evaluate = CompileToken(element, expressions, configured);
        return http =>
        {
            if (evaluate(PolicyContext.Get(http)) is { } token)
                http.Request.Headers.Authorization = token;
            return Task.FromResult(PolicyOutcome.Continue);
        };
    }
}
