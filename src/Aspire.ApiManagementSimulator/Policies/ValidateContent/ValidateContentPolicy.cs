using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Json.Schema;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal sealed class ValidateContentPolicy
{
    private static readonly Meter Meter = new(PolicyPipeline.TelemetryName);
    private static readonly Counter<long> Violations = Meter.CreateCounter<long>("apim.policy.content_validation.violations");
    private readonly Dictionary<string, Rule> _rules;
    private readonly Dictionary<string, string> _mappedTypes;
    private readonly string? _anyType, _missingType, _variable;
    private readonly ActionKind _unspecified, _sizeExceeded;
    private readonly int _maxSize;
    private readonly bool _response;

    private ValidateContentPolicy(Dictionary<string, Rule> rules, Dictionary<string, string> mappedTypes,
        string? anyType, string? missingType, string? variable, ActionKind unspecified, ActionKind sizeExceeded,
        int maxSize, bool response)
    {
        _rules = rules; _mappedTypes = mappedTypes; _anyType = anyType; _missingType = missingType;
        _variable = variable; _unspecified = unspecified; _sizeExceeded = sizeExceeded;
        _maxSize = maxSize; _response = response;
    }

    internal static Func<HttpContext, Task<bool>> Compile(XElement element, PolicySchemaRegistry schemas, bool response)
    {
        Attributes(element, "unspecified-content-type-action", "max-size", "size-exceeded-action", "errors-variable-name");
        var unspecified = ParseAction(Required(element, "unspecified-content-type-action"));
        var sizeExceeded = ParseAction(Required(element, "size-exceeded-action"));
        if (!int.TryParse(Required(element, "max-size"), NumberStyles.None, CultureInfo.InvariantCulture, out var maxSize) ||
            maxSize is < 1 or > PolicySettings.MaxBodyBytes)
            throw new InvalidOperationException("Content policy max-size must be between 1 and 1048576 bytes.");
        var variable = (string?)element.Attribute("errors-variable-name");
        if (variable is not null && !ValidateJwtPolicy.IsVariableName(variable))
            throw new InvalidOperationException("Invalid content validation variable.");
        var rules = new Dictionary<string, Rule>(StringComparer.OrdinalIgnoreCase);
        var mapped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? any = null, missing = null;
        var hasMap = false;
        foreach (var child in element.Elements())
        {
            if (child.Name == "content-type-map" && !hasMap && rules.Count == 0)
            {
                hasMap = true;
                Attributes(child, "any-content-type-value", "missing-content-type-value");
                if (HasNonWhitespaceText(child)) throw InvalidPolicy();
                any = OptionalMediaType(child, "any-content-type-value");
                missing = OptionalMediaType(child, "missing-content-type-value");
                foreach (var mapping in child.Elements())
                {
                    if (mapping.Name != "type") throw InvalidPolicy();
                    Attributes(mapping, "from", "to");
                    Empty(mapping);
                    if (!mapped.TryAdd(ParseMediaType(Required(mapping, "from")), ParseMediaType(Required(mapping, "to"))))
                        throw InvalidPolicy();
                }
            }
            else if (child.Name == "content")
            {
                Attributes(child, "type", "validate-as", "schema-id", "schema-ref", "action",
                    "allow-additional-properties", "case-insensitive-property-names");
                Empty(child);
                var type = ParseMediaType(Required(child, "type"));
                if (Required(child, "validate-as") != "json" ||
                    !(type == "application/json" || type.EndsWith("+json", StringComparison.Ordinal)) ||
                    Boolean(child, "case-insensitive-property-names", false))
                    throw new InvalidOperationException("Only case-sensitive JSON content validation is supported.");
                var action = ParseAction(Required(child, "action"));
                var id = (string?)child.Attribute("schema-id");
                var reference = (string?)child.Attribute("schema-ref");
                bool? additional = child.Attribute("allow-additional-properties") is null ? null :
                    Boolean(child, "allow-additional-properties", false);
                var schema = action == ActionKind.Ignore && id is null && reference is null ? null :
                    schemas.Get(id is null ? null : Literal(id), reference is null ? null : Literal(reference), additional);
                if (!rules.TryAdd(type, new Rule(action, schema))) throw InvalidPolicy();
            }
            else throw InvalidPolicy();
        }
        foreach (var target in mapped.Values.Concat(new[] { any, missing }.OfType<string>()))
            if (!rules.ContainsKey(target)) throw InvalidPolicy();
        return new ValidateContentPolicy(rules, mapped, any, missing, variable,
            unspecified, sizeExceeded, maxSize, response).ApplyAsync;
    }

    private Task<bool> ApplyAsync(HttpContext http)
    {
        var context = PolicyContext.Get(http);
        var errors = new JsonArray();
        if (_variable is not null) context.AssignVariable(_variable, errors);
        var headers = _response ? http.Response.Headers : http.Request.Headers;
        var body = _response ? context.ResponseBody : context.RequestBody;
        var contentLength = _response ? http.Response.ContentLength : http.Request.ContentLength;

        if ((contentLength > _maxSize || body?.Bytes.Length > _maxSize) &&
            !Report(context, errors, "SizeExceeded", _sizeExceeded))
            return Task.FromResult(false);

        var header = headers.ContentType.ToString();
        var parsed = MediaTypeHeaderValue.TryParse(header, out var mediaType);
        var originalType = parsed ? mediaType!.MediaType : null;
        string? type;
        if (originalType is not null && _mappedTypes.TryGetValue(originalType, out var mapped))
            type = mapped;
        else if (string.IsNullOrWhiteSpace(header)) type = _missingType ?? _anyType;
        else type = _anyType ?? originalType;
        if (type is null || !_rules.TryGetValue(type, out var rule))
            return Task.FromResult(Report(context, errors, "UnspecifiedContentType", _unspecified));
        if (rule.Action == ActionKind.Ignore) return Task.FromResult(true);

        if (headers.TryGetValue("Content-Encoding", out var encoding) &&
            !string.Equals(encoding.ToString(), "identity", StringComparison.OrdinalIgnoreCase) ||
            mediaType?.CharSet is { } charset &&
            !string.Equals(charset.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(Report(context, errors, "UnsupportedEncoding", rule.Action));

        if (body is null || body.Bytes.Length == 0)
            return Task.FromResult(Report(context, errors, "InvalidJson", rule.Action));

        try
        {
            using var document = JsonDocument.Parse(body.Bytes);
            if (PolicySchemaRegistry.HasDuplicateProperties(document.RootElement))
                return Task.FromResult(Report(context, errors, "DuplicateJsonProperty", rule.Action));
            if (!rule.Schema!.Evaluate(document.RootElement).IsValid)
                return Task.FromResult(Report(context, errors, "SchemaMismatch", rule.Action));
        }
        catch (JsonException)
        {
            return Task.FromResult(Report(context, errors, "InvalidJson", rule.Action));
        }
        return Task.FromResult(true);
    }

    private bool Report(PolicyContext context, JsonArray errors, string reason, ActionKind action)
    {
        if (action == ActionKind.Ignore) return true;
        var actionName = action == ActionKind.Prevent ? "prevent" : "detect";
        errors.Add(new JsonObject { ["ValidationRule"] = reason, ["Action"] = actionName,
            ["Type"] = _response ? "ResponseBody" : "RequestBody" });
        // Do not emit schema IDs, property paths, validation library messages or payload data.
        Violations.Add(1, new KeyValuePair<string, object?>("apim.validation.reason", reason),
            new KeyValuePair<string, object?>("apim.validation.action", actionName),
            new KeyValuePair<string, object?>("apim.policy.section", context.Section));
        if (action == ActionKind.Detect) return true;

        var http = context.Http;
        context.LastError ??= new("validate-content", reason, "Content validation failed.", context.Section);
        context.PolicyRejectionStatus = _response ? StatusCodes.Status502BadGateway : StatusCodes.Status400BadRequest;
        http.Response.Clear();
        if (context.ResponseIsBuffered)
        {
            http.Response.Body.SetLength(0);
            http.Response.Body.Position = 0;
        }
        context.ResponseBodyChanged = true;
        context.ResponseBody = null;
        http.Response.StatusCode = context.PolicyRejectionStatus.Value;
        return false;
    }

    private static string? OptionalMediaType(XElement element, string name) =>
        element.Attribute(name) is null ? null : ParseMediaType(Required(element, name));

    private static string ParseMediaType(string value)
    {
        if (!MediaTypeHeaderValue.TryParse(value, out var type) || type.Parameters.Count != 0 ||
            type.MediaType is not { } mediaType || mediaType.Contains('*'))
            throw InvalidPolicy();
        return mediaType.ToLowerInvariant();
    }

    private static ActionKind ParseAction(string action) => action switch
    {
        "ignore" => ActionKind.Ignore, "detect" => ActionKind.Detect, "prevent" => ActionKind.Prevent,
        _ => throw InvalidPolicy()
    };

    private static InvalidOperationException InvalidPolicy() => new("Unsupported or invalid content validation policy.");
    private enum ActionKind { Ignore, Detect, Prevent }
    private sealed record Rule(ActionKind Action, JsonSchema? Schema);
}
