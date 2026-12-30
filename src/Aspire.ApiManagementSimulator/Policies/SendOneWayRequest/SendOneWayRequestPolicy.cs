using System.Xml.Linq;

namespace Aspire.ApiManagementSimulator;

internal static class SendOneWayRequestPolicy
{
    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element, PolicyExpressions expressions,
        string? protectedHeader, bool configured, bool identityConfigured) =>
        SendRequestPolicy.Compile(element, expressions, protectedHeader, configured, identityConfigured, oneWay: true);
}
