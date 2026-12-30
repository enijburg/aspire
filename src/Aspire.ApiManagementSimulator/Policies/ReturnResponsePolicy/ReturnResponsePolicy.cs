using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class ReturnResponsePolicy
{
    internal static Func<HttpContext, Task<bool>> Compile(XElement element)
    {
        Attributes(element);
        var children = element.Elements().ToArray();
        var status = children.SingleOrDefault(child => child.Name == "set-status");
        var body = children.SingleOrDefault(child => child.Name == "set-body");
        if (status is null || children.Any(child => child.Name != "set-status" && child.Name != "set-body"))
        {
            throw new InvalidOperationException("Only set-status and optional literal set-body are supported.");
        }
        Attributes(status, "code");
        Empty(status);
        var code = Status(status, "code", 0);
        if (body is not null)
        {
            Attributes(body);
            if (body.HasElements)
            {
                throw new InvalidOperationException("Only a literal response body is supported.");
            }
        }
        var message = Literal(body?.Value ?? "");
        return async context =>
        {
            context.Response.StatusCode = code;
            await context.Response.WriteAsync(message, context.RequestAborted);
            return false;
        };
    }
}
