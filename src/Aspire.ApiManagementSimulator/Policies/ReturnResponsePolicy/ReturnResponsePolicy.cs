using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class ReturnResponsePolicy
{
    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element, PolicyExpressions expressions, string? protectedHeader)
    {
        Attributes(element);
        var status = element.Elements("set-status").ToArray();
        var body = element.Elements("set-body").ToArray();
        if (status.Length > 1 || body.Length > 1 ||
            element.Elements().Any(child => child.Name != "set-status" && child.Name != "set-body" && child.Name != "set-header"))
            throw new InvalidOperationException("Invalid return-response children.");
        var setStatus = status.Length == 0 ? null : SetStatusPolicy.Compile(status[0]);
        var setBody = body.Length == 0 ? null : SetBodyPolicy.Compile(body[0], expressions, response: true);
        var headers = element.Elements("set-header").Select(child =>
            SetHeaderPolicy.Compile(child, protectedHeader, expressions, response: true)).ToArray();
        return async http =>
        {
            PolicyContext.Get(http).ResetResponse();
            http.Response.StatusCode = StatusCodes.Status200OK;
            if (setStatus is not null) await setStatus(http);
            foreach (var header in headers) await header(http);
            if (setBody is not null) await setBody(http);
            else if (PolicyContext.Get(http).ResponseIsBuffered)
                await PolicyContext.Get(http).SetResponseBodyAsync("");
            return PolicyOutcome.Respond;
        };
    }
}
