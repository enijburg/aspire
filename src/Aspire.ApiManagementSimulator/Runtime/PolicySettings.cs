using System.Text.RegularExpressions;
using Aspire.GatewaySimulators;

namespace Aspire.ApiManagementSimulator;

internal sealed partial class PolicySettings
{
    internal const int MaxBodyBytes = 1024 * 1024;
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    internal GatewayOptions Options { get; }

    internal PolicySettings(GatewayOptions options)
    {
        Options = options;
        foreach (var (name, value) in options.NamedValues)
            Add(name, value);
        foreach (var (name, path) in options.NamedValueFiles)
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 8192)
                throw new InvalidOperationException("Invalid named-value file.");
            Add(name, File.ReadAllText(path).TrimEnd('\r', '\n'));
        }
    }

    private void Add(string name, string value)
    {
        if (!ValidName().IsMatch(name) || value.Length > 8192 || !_values.TryAdd(name, value))
            throw new InvalidOperationException("Invalid or duplicate named value.");
    }

    // Substitutions are data, never C# source. Mask references before syntax parsing,
    // then expand only string tokens and literal text in the interpreted AST.
    internal string Mask(string source) => NamedReference().Replace(source, match =>
    {
        var name = match.Groups[1].Value;
        if (!_values.ContainsKey(name))
            throw new InvalidOperationException("Unknown policy named value.");
        return "\uE000" + name + "\uE001";
    });

    internal string Expand(string text) => MaskedReference().Replace(text, match =>
        _values.TryGetValue(match.Groups[1].Value, out var value) ? value :
            throw new InvalidOperationException("Unknown policy named value."));

    internal string Literal(string text) => Expand(Mask(text));

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidName();
    [GeneratedRegex(@"\{\{([A-Za-z0-9_-]{1,64})\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex NamedReference();
    [GeneratedRegex("\uE000([A-Za-z0-9_-]{1,64})\uE001", RegexOptions.CultureInvariant)]
    private static partial Regex MaskedReference();
}
