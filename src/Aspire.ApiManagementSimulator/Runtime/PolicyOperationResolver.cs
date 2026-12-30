using Aspire.GatewaySimulators;
using Microsoft.AspNetCore.Routing;

namespace Aspire.ApiManagementSimulator;

// Immutable, startup-compiled method/path templates. Identical and equally specific
// overlapping templates are rejected instead of depending on registration order.
internal sealed class PolicyOperationResolver
{
    private readonly List<Operation> _operations = [];
    internal bool IsConfigured => _operations.Count > 0;

    internal void Add(string id, PolicyOperationOptions options, IReadOnlyDictionary<string, PolicyPipeline> pipelines, string routePrefix)
    {
        if (_operations.Count >= 64 || id.Length is < 1 or > 64 ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            _operations.Any(entry => entry.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ||
            options.Method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS"))
            throw new InvalidOperationException("Invalid simulator operation.");
        var prefix = routePrefix.TrimEnd('/');
        if (prefix.Length != 0 && !options.Path.Equals(prefix, StringComparison.OrdinalIgnoreCase) &&
            !options.Path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Operation path must belong to the configured data-plane prefix.");
        var segments = Split(options.Path);
        if (segments is null) throw new InvalidOperationException("Invalid operation path template.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var template = segments.Select(segment =>
        {
            if (segment.StartsWith('{') && segment.EndsWith('}'))
            {
                var name = segment[1..^1];
                if (name.Length is < 1 or > 64 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ||
                    !names.Add(name))
                    throw new InvalidOperationException("Invalid operation path parameter.");
                return new Segment(null, name);
            }
            if (segment.Contains('{') || segment.Contains('}'))
                throw new InvalidOperationException("Invalid operation path segment.");
            return new Segment(segment, null);
        }).ToArray();
        var operation = new Operation(id, options.Method, template, pipelines);
        if (_operations.Any(existing => existing.Method == operation.Method &&
            existing.Specificity == operation.Specificity && Overlaps(existing.Template, template)))
            throw new InvalidOperationException("Ambiguous operation path templates.");
        _operations.Add(operation);
        _operations.Sort((a, b) => b.Specificity.CompareTo(a.Specificity));
    }

    internal static bool ValidPrefix(string prefix, string parent)
    {
        if (Split(prefix) is null || prefix.Contains('{') || prefix.Contains('}')) return false;
        var normalized = parent.TrimEnd('/');
        return normalized.Length == 0 || prefix.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
            prefix.StartsWith(normalized + "/", StringComparison.OrdinalIgnoreCase);
    }

    internal IEnumerable<string> Describe() => _operations.SelectMany(operation =>
        operation.Pipelines.Select(pair => $"operation:{operation.Id}/{pair.Key}: {pair.Value.Describe()}"));

    internal Match? Resolve(HttpRequest request)
    {
        var segments = Split(request.Path.Value ?? "");
        if (segments is null || segments.Any(segment => segment.Contains('{') || segment.Contains('}'))) return null;
        foreach (var operation in _operations)
        {
            if (!operation.Method.Equals(request.Method, StringComparison.Ordinal) ||
                operation.Template.Length != segments.Length) continue;
            var parameters = new RouteValueDictionary();
            var matches = true;
            for (var i = 0; i < segments.Length; i++)
            {
                var template = operation.Template[i];
                if (template.Parameter is { } parameter) parameters.Add(parameter, segments[i]);
                else if (!string.Equals(template.Literal, segments[i], StringComparison.OrdinalIgnoreCase))
                {
                    matches = false;
                    break;
                }
            }
            if (matches) return new Match(operation.Id, operation.Pipelines, parameters);
        }
        return null;
    }

    private static string[]? Split(string path)
    {
        if (path.Length is < 1 or > 2048 || path[0] != '/' || path.Contains("//", StringComparison.Ordinal) ||
            path.Any(c => c is '%' or '?' or '#' or '\\' || char.IsControl(c)))
            return null;
        if (path == "/") return [];
        var segments = path[1..].Split('/');
        return segments.Length <= 32 && segments.All(segment => segment.Length > 0 && segment is not ("." or ".."))
            ? segments : null;
    }

    private static bool Overlaps(Segment[] a, Segment[] b) =>
        a.Length == b.Length && a.Zip(b).All(pair => pair.First.Literal is null || pair.Second.Literal is null ||
            string.Equals(pair.First.Literal, pair.Second.Literal, StringComparison.OrdinalIgnoreCase));

    internal sealed record Match(string Id, IReadOnlyDictionary<string, PolicyPipeline> Pipelines, RouteValueDictionary Parameters);
    private sealed record Segment(string? Literal, string? Parameter);
    private sealed record Operation(string Id, string Method, Segment[] Template, IReadOnlyDictionary<string, PolicyPipeline> Pipelines)
    {
        internal int Specificity => Template.Count(segment => segment.Literal is not null);
    }
}
