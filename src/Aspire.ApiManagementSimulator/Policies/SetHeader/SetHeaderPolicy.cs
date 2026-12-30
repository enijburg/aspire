using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class SetHeaderPolicy
{
    internal static Func<HttpContext, Task<bool>> Compile(XElement element, string? protectedHeader,
        PolicyExpressions expressions, bool response = false)
    {
        Attributes(element, "name", "exists-action");
        var name = Header(element);
        var action = (string?)element.Attribute("exists-action") ?? "override";
        var rawValues = ValueTexts(element);
        if (!response && action == "override" && rawValues.Length == 1 &&
            TrustedHeaderExpression.Compile(rawValues[0].Trim(), protectedHeader) is { } source)
        {
            ValidateName(name, protectedHeader);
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

        var apply = CompileMutation(element, protectedHeader, expressions);
        return http =>
        {
            var context = PolicyContext.Get(http);
            apply(context, response ? http.Response.Headers : http.Request.Headers);
            return Task.FromResult(true);
        };
    }

    internal static Action<PolicyContext, IHeaderDictionary> CompileMutation(XElement element,
        string? protectedHeader, PolicyExpressions expressions)
    {
        Attributes(element, "name", "exists-action");
        var name = Header(element);
        ValidateName(name, protectedHeader);
        var action = (string?)element.Attribute("exists-action") ?? "override";
        var rawValues = ValueTexts(element);
        if ((action == "delete" ? rawValues.Length != 0 : rawValues.Length == 0) ||
            action is not ("override" or "delete" or "append" or "skip"))
            throw new InvalidOperationException("Unsupported header action or value count.");

        var dynamic = rawValues.Any(value => value.TrimStart().StartsWith("@(", StringComparison.Ordinal) ||
            value.TrimStart().StartsWith("@{", StringComparison.Ordinal));
        if (dynamic && (action != "override" || rawValues.Length != 1 ||
            rawValues.Any(value => value.Contains("context.Request.Headers", StringComparison.Ordinal))))
            throw new InvalidOperationException("Dynamic headers require one override value; direct request identity reads require trusted mapping.");
        if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
            (action is "append" or "skip" || rawValues.Length > 1))
            throw new InvalidOperationException("Authorization must be replaced or removed, never appended.");
        var values = rawValues.Select(expressions.Text).ToArray();
        return (context, headers) =>
        {
            if (action == "skip" && headers.ContainsKey(name)) return;
            if (action == "delete") { headers.Remove(name); return; }
            var evaluated = values.Select(value => value(context)).ToArray();
            if (evaluated.Any(value => value.Length > 16 * 1024 || value.Any(char.IsControl)) ||
                name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
                evaluated.Any(value => string.IsNullOrWhiteSpace(value) || value.Equals("Bearer ", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Invalid evaluated header value.");
            if (action == "append") headers.Append(name, evaluated);
            else { headers.Remove(name); headers[name] = evaluated; }
        };
    }

    private static void ValidateName(string name, string? protectedHeader)
    {
        if (string.Equals(name, protectedHeader, StringComparison.OrdinalIgnoreCase) || ForbiddenHeader(name))
            throw new InvalidOperationException("Policy cannot modify a protected or transport header.");
    }
}
