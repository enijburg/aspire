using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal static class ChoosePolicy
{
    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element, PolicyExpressions expressions,
        Func<IEnumerable<XElement>, PolicyPipeline> compileChildren, out bool mayReadRequestBody, out bool responseBuffer, out IReadOnlyList<PolicyPipeline> compiledBranches)
    {
        Attributes(element, "id");
        var branches = new List<(Func<PolicyContext, object?> Condition, bool Capture, bool ResponseBody, PolicyPipeline Pipeline)>();
        PolicyPipeline? otherwise = null;
        foreach (var child in element.Elements())
        {
            if (HasNonWhitespaceText(child)) throw new InvalidOperationException("Invalid choose branch.");
            if (child.Name == "when" && otherwise is null)
            {
                Attributes(child, "condition");
                var condition = expressions.Compile((string?)child.Attribute("condition") ??
                    throw new InvalidOperationException("Missing choose condition."));
                var capture = expressions.TakeRequestBodyRequirement();
                var responseBody = expressions.TakeResponseBodyRequirement();
                branches.Add((condition, capture, responseBody, compileChildren(child.Elements())));
            }
            else if (child.Name == "otherwise" && otherwise is null && branches.Count > 0)
            {
                Attributes(child);
                otherwise = compileChildren(child.Elements());
            }
            else throw new InvalidOperationException("Unsupported or invalid choose branch.");
        }
        if (branches.Count == 0) throw new InvalidOperationException("Choose requires at least one when branch.");
        mayReadRequestBody = branches.Any(branch => branch.Capture || branch.Pipeline.MayReadRequestBody) ||
            otherwise?.MayReadRequestBody == true;
        responseBuffer = branches.Any(branch => branch.ResponseBody || branch.Pipeline.RequiresResponseBuffer) ||
            otherwise?.RequiresResponseBuffer == true;
        compiledBranches = otherwise is null ? branches.Select(branch => branch.Pipeline).ToArray() : branches.Select(branch => branch.Pipeline).Append(otherwise).ToArray();
        return async http =>
        {
            var context = PolicyContext.Get(http);
            foreach (var branch in branches)
            {
                if (branch.Capture) await context.CaptureRequestAsync();
                if (PolicyExpressions.AsBool(branch.Condition(context)))
                    return await branch.Pipeline.ApplyAsync(http);
            }
            return otherwise is null ? PolicyOutcome.Continue : await otherwise.ApplyAsync(http);
        };
    }
}
