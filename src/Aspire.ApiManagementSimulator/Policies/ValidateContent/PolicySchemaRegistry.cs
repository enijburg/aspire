using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.GatewaySimulators;
using Json.Schema;

namespace Aspire.ApiManagementSimulator;

// All schema data is read from explicitly registered local files during policy compilation.
// Resolve only bounded, nonrecursive document-local references before invoking the validator.
internal sealed class PolicySchemaRegistry
{
    private const int MaxSchemaBytes = 128 * 1024;
    private const int MaxExpansionCharacters = 1024 * 1024;
    private const string Draft7 = "http://json-schema.org/draft-07/schema#";
    private const string Draft202012 = "https://json-schema.org/draft/2020-12/schema";
    private const string Draft201909 = "https://json-schema.org/draft/2019-09/schema";
    private readonly Dictionary<string, JsonObject> _documents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Id, string Reference, bool? Additional), JsonSchema> _compiled = new();
    private readonly string? _defaultId;

    internal PolicySchemaRegistry(GatewayOptions options)
    {
        if (options.PolicySchemaFiles.Count > 64)
            throw InvalidSchema();
        foreach (var (id, path) in options.PolicySchemaFiles)
        {
            if (!ValidId(id) || !File.Exists(path) || new FileInfo(path).Length > MaxSchemaBytes)
                throw InvalidSchema();
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            if (HasDuplicateProperties(document.RootElement) ||
                JsonNode.Parse(document.RootElement.GetRawText()) is not JsonObject schema ||
                !_documents.TryAdd(id, schema))
                throw InvalidSchema();
        }
        _defaultId = options.DefaultPolicySchema;
        if (_defaultId is not null && !_documents.ContainsKey(_defaultId))
            throw InvalidSchema();
    }

    private static bool ValidId(string id) => id.Length is > 0 and <= 64 &&
        !id.Contains("__", StringComparison.Ordinal) &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    internal JsonSchema Get(string? id, string? reference, bool? additional)
    {
        id ??= _defaultId;
        if (id is null || !_documents.TryGetValue(id, out var document))
            throw new InvalidOperationException("Content policy requires a registered JSON schema.");

        var pointer = reference ?? "#";
        var key = (id.ToUpperInvariant(), pointer, additional);
        if (_compiled.TryGetValue(key, out var existing)) return existing;
        var source = Resolve(document, pointer);
        if (source is not JsonObject schema) throw InvalidSchema();
        var dialect = (string?)schema["$schema"] ?? (string?)document["$schema"] ?? Draft202012;
        if (dialect is not (Draft7 or Draft201909 or Draft202012))
            throw InvalidSchema();
        var budget = MaxExpansionCharacters;
        var normalized = Expand(schema, document, dialect, additional,
            new HashSet<JsonNode>(ReferenceEqualityComparer.Instance), ref budget, root: true, depth: 0);
        if (normalized is JsonObject root) root["$schema"] = dialect;
        var compiled = JsonSchema.FromText(normalized.ToJsonString(), new BuildOptions());
        _compiled.Add(key, compiled);
        return compiled;
    }

    private static JsonNode Expand(JsonNode source, JsonObject document, string dialect, bool? additional,
        HashSet<JsonNode> active, ref int budget, bool root, int depth)
    {
        if (depth > 48 || !active.Add(source)) throw InvalidSchema();
        budget -= source.ToJsonString().Length;
        if (budget < 0) throw InvalidSchema();
        try
        {
            if (source is JsonValue scalar && scalar.TryGetValue<bool>(out _)) return scalar.DeepClone();
            if (source is not JsonObject item) throw InvalidSchema();
            // Resource identifiers and dynamic/recursive references change pointer scope.
            // This simulator intentionally supports only plain local JSON pointers.
            if (item.ContainsKey("$dynamicRef") || item.ContainsKey("$recursiveRef") ||
                item.ContainsKey("$dynamicAnchor") || item.ContainsKey("$recursiveAnchor") ||
                item.ContainsKey("$anchor") || item.ContainsKey("$vocabulary") || item.ContainsKey("nullable") ||
                !root && (item.ContainsKey("$id") || item.ContainsKey("$schema")))
                throw InvalidSchema();

            JsonNode? referenced = null;
            if (item.TryGetPropertyValue("$ref", out var reference))
            {
                if (reference is not JsonValue value || !value.TryGetValue<string>(out var pointer))
                    throw InvalidSchema();
                referenced = Expand(Resolve(document, pointer), document, dialect, additional, active,
                    ref budget, root: false, depth: depth + 1);
                if (dialect == Draft7) return referenced;
            }

            var result = new JsonObject();
            foreach (var (name, value) in item)
            {
                if (name is "$id" or "$schema" or "$ref" or "$defs" or "definitions") continue;
                if (name is "properties" or "patternProperties" or "dependentSchemas")
                {
                    if (value is not JsonObject children) throw InvalidSchema();
                    var map = new JsonObject();
                    foreach (var (childName, child) in children)
                        map.Add(childName, Expand(child ?? throw InvalidSchema(), document, dialect, additional,
                            active, ref budget, root: false, depth: depth + 1));
                    result.Add(name, map);
                }
                else if (name == "dependencies")
                {
                    if (value is not JsonObject dependencies) throw InvalidSchema();
                    var map = new JsonObject();
                    foreach (var (childName, child) in dependencies)
                        map.Add(childName, child is JsonArray ? child.DeepClone() :
                            Expand(child ?? throw InvalidSchema(), document, dialect, additional,
                                active, ref budget, root: false, depth: depth + 1));
                    result.Add(name, map);
                }
                else if (name is "allOf" or "anyOf" or "oneOf" or "prefixItems" || name == "items" && value is JsonArray)
                {
                    if (value is not JsonArray children) throw InvalidSchema();
                    var list = new JsonArray();
                    foreach (var child in children)
                        list.Add(Expand(child ?? throw InvalidSchema(), document, dialect, additional,
                            active, ref budget, root: false, depth: depth + 1));
                    result.Add(name, list);
                }
                else if (name is "items" or "additionalItems" or "contains" or "additionalProperties" or
                         "unevaluatedProperties" or "unevaluatedItems" or "propertyNames" or "if" or "then" or "else" or "not" or "contentSchema")
                {
                    result.Add(name, Expand(value ?? throw InvalidSchema(), document, dialect, additional,
                        active, ref budget, root: false, depth: depth + 1));
                }
                else result.Add(name, value?.DeepClone());
            }

            if (additional is { } allow && (result.ContainsKey("properties") || result.ContainsKey("patternProperties") ||
                result.ContainsKey("additionalProperties") || result["type"]?.ToJsonString() == "\"object\"" ||
                result["type"] is JsonArray types && types.Any(type => type?.ToJsonString() == "\"object\"")))
                result["additionalProperties"] = JsonValue.Create(allow);
            if (referenced is not null)
            {
                if (result["allOf"] is not JsonArray allOf)
                    result["allOf"] = allOf = new JsonArray();
                allOf.Insert(0, referenced);
            }
            return result;
        }
        finally { active.Remove(source); }
    }

    private static JsonNode Resolve(JsonObject document, string pointer)
    {
        if (pointer == "#") return document;
        if (!pointer.StartsWith("#/", StringComparison.Ordinal) || pointer.Length > 1024)
            throw InvalidSchema();
        JsonNode? node = document;
        foreach (var token in Uri.UnescapeDataString(pointer[2..]).Split('/'))
        {
            for (var i = 0; i < token.Length; i++)
                if (token[i] == '~' && (i + 1 == token.Length || token[++i] is not ('0' or '1')))
                    throw InvalidSchema();
            var name = token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            node = node switch
            {
                JsonObject obj => obj[name],
                JsonArray array when name.Length > 0 && (name.Length == 1 || name[0] != '0') &&
                    int.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out var index) && index >= 0 && index < array.Count => array[index],
                _ => null
            };
            if (node is null) throw InvalidSchema();
            // The simulator supports a single schema resource. A pointer must never
            // select or traverse an embedded resource, whose fragment base differs.
            if (node is JsonObject resource && (resource["$id"] is JsonValue || resource["$schema"] is JsonValue))
                throw InvalidSchema();
        }
        return node ?? throw InvalidSchema();
    }

    internal static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value)) return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                if (HasDuplicateProperties(item)) return true;
        return false;
    }

    private static InvalidOperationException InvalidSchema() => new("Invalid or unsupported local content schema.");
}
