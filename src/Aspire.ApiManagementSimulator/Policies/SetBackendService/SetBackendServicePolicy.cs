using System.Xml.Linq;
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
}
