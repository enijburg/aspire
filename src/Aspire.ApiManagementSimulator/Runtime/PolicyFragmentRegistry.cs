using System.Xml;
using System.Xml.Linq;
using Aspire.GatewaySimulators;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

// Load trusted local XML only; expand at startup and bound both depth and aggregate nodes.
internal sealed class PolicyFragmentRegistry
{
    private readonly Dictionary<string, XElement> _fragments = new(StringComparer.OrdinalIgnoreCase);

    internal PolicyFragmentRegistry(GatewayOptions options)
    {
        if (options.PolicyFragments.Count > 64) throw new InvalidOperationException("Too many policy fragments.");
        foreach (var (id, path) in options.PolicyFragments)
        {
            ValidateId(id);
            var root = Read(path);
            if (root.Name != "fragment" || root.HasAttributes || HasNonWhitespaceText(root) ||
                root.Descendants().Any(node => node.Name.LocalName is "policies" or "base" or "inbound" or "backend" or "outbound" or "on-error") ||
                !_fragments.TryAdd(id, root))
                throw new InvalidOperationException("Invalid policy fragment.");
        }
        // Validate even unused fragment references and cycles.
        foreach (var root in _fragments.Values)
            Expand(new XElement(root));
    }

    internal static void ValidateId(string id)
    {
        if (id.Length is < 1 or > 64 || id.Contains("__", StringComparison.Ordinal) ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidOperationException("Invalid policy registration identifier.");
    }

    internal static XElement Read(string path)
    {
        using var reader = XmlReader.Create(path, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64 * 1024
        });
        var root = XDocument.Load(reader).Root ?? throw new InvalidOperationException("Empty policy document.");
        if (root.Descendants().Any(element => element.Ancestors().Take(25).Count() > 24))
            throw new InvalidOperationException("Policy nesting limit exceeded.");
        return root;
    }

    internal void Expand(XElement root)
    {
        var count = 0;
        ExpandChildren(root, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0, ref count);
    }

    private void ExpandChildren(XElement root, HashSet<string> stack, int depth, ref int count)
    {
        if (depth > 24) throw new InvalidOperationException("Policy fragment nesting limit exceeded.");
        foreach (var child in root.Elements().ToArray())
        {
            if (++count > 2048) throw new InvalidOperationException("Expanded policy document limit exceeded.");
            if (child.Name == "include-fragment")
            {
                Attributes(child, "fragment-id");
                Empty(child);
                var id = Required(child, "fragment-id");
                if (!_fragments.TryGetValue(id, out var fragment) || !stack.Add(id))
                    throw new InvalidOperationException("Missing or cyclic policy fragment.");
                var copy = new XElement(fragment);
                ExpandChildren(copy, stack, depth + 1, ref count);
                stack.Remove(id);
                child.ReplaceWith(copy.Elements().ToArray());
            }
            else ExpandChildren(child, stack, depth + 1, ref count);
        }
    }
}
