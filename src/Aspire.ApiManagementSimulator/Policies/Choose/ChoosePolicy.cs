using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class ChoosePolicy
{
    internal static Func<HttpContext, Task<bool>> Compile(XElement element, PolicyExpressions expressions,
        Func<IEnumerable<XElement>, PolicyPipeline> compileChildren)
    {
        Attributes(element);
        var branches = new List<(Func<PolicyContext, object?> Condition, PolicyPipeline Pipeline)>();
        PolicyPipeline? otherwise = null;
        foreach (var child in element.Elements())
        {
            if (HasNonWhitespaceText(child)) throw new InvalidOperationException("Invalid choose branch.");
            if (child.Name == "when" && otherwise is null)
            {
                Attributes(child, "condition");
                var condition = expressions.Compile((string?)child.Attribute("condition") ??
                    throw new InvalidOperationException("Missing choose condition."));
                branches.Add((condition, compileChildren(child.Elements())));
            }
            else if (child.Name == "otherwise" && otherwise is null && branches.Count > 0)
            {
                Attributes(child);
                otherwise = compileChildren(child.Elements());
            }
            else throw new InvalidOperationException("Invalid choose branch.");
        }
        if (branches.Count == 0) throw new InvalidOperationException("Choose requires at least one when branch.");
        return async http =>
        {
            var context = PolicyContext.Get(http);
            foreach (var branch in branches)
                if (PolicyExpressions.AsBool(branch.Condition(context)))
                    return await branch.Pipeline.ApplyAsync(http);
            return otherwise is null || await otherwise.ApplyAsync(http);
        };
    }
}
