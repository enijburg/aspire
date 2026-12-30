using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class SetHeaderPolicy
{
    internal static Func<HttpContext, Task<bool>> Compile(XElement element, string? protectedHeader)
    {
        Attributes(element, "name", "exists-action");
        var name = Header(element);
        if (string.Equals(name, protectedHeader, StringComparison.OrdinalIgnoreCase) ||
            ForbiddenHeader(name))
        {
            throw new InvalidOperationException("Policy cannot modify a protected or transport header.");
        }
        var action = Required(element, "exists-action");
        var rawValues = ValueTexts(element);
        if ((action == "override" && rawValues.Length == 0) ||
            (action == "delete" && rawValues.Length != 0) ||
            action is not ("override" or "delete"))
        {
            throw new InvalidOperationException("Only header override and delete are supported.");
        }

        // A dynamic identity mapping always produces exactly one trusted value.
        // Never append to, or rely on, a caller-supplied destination header.
        if (action == "override" && rawValues.Length == 1 &&
            TrustedHeaderExpression.Compile(rawValues[0].Trim(), protectedHeader) is { } source)
        {
            return context =>
            {
                context.Request.Headers.Remove(name);
                var value = source(context);
                if (value is null)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.FromResult(false);
                }
                context.Request.Headers[name] = value;
                return Task.FromResult(true);
            };
        }

        var values = rawValues.Select(Literal).ToArray();
        return context =>
        {
            context.Request.Headers.Remove(name);
            if (action == "override")
            {
                context.Request.Headers[name] = values;
            }
            return Task.FromResult(true);
        };
    }
}
