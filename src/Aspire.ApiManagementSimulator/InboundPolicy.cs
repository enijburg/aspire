using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Aspire.GatewaySimulators;

namespace Aspire.ApiManagementSimulator;

// Deliberately small, strict APIM policy subset; no general expression evaluation.
internal sealed class InboundPolicy
{
    private readonly List<Func<HttpContext, Task<bool>>> _actions = [];

    private readonly HashSet<string> _validatedTokenVariables = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    private InboundPolicy(TimeProvider clock) => _clock = clock;

    public string? BackendAddress { get; private set; }

    public static InboundPolicy Load(string? path, string? protectedHeader, TimeProvider? clock = null)
    {
        var policy = new InboundPolicy(clock ?? TimeProvider.System);
        if (string.IsNullOrWhiteSpace(path))
        {
            return policy;
        }

        using var reader = XmlReader.Create(path, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 64 * 1024
        });
        var root = XDocument.Load(reader).Root;
        if (root is null || root.Name != "policies" || root.HasAttributes || HasNonWhitespaceText(root))
        {
            throw new InvalidOperationException("Expected a policies XML root.");
        }

        var sections = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in root.Elements())
        {
            if (section.Name.Namespace != XNamespace.None || section.HasAttributes || HasNonWhitespaceText(section) ||
                !sections.Add(section.Name.LocalName) ||
                section.Name.LocalName is not ("inbound" or "backend" or "outbound" or "on-error"))
            {
                throw new InvalidOperationException("Unsupported or duplicate policy section.");
            }

            foreach (var element in section.Elements())
            {
                if (element.Name == "base" && !element.HasAttributes && !element.HasElements &&
                    string.IsNullOrWhiteSpace(element.Value))
                {
                    continue; // There are no inherited scopes in the simulator.
                }
                if (section.Name != "inbound")
                {
                    throw new InvalidOperationException("Only inbound policies are supported.");
                }
                policy.Add(element, protectedHeader);
            }
        }
        return policy;
    }

    public async Task<bool> ApplyAsync(HttpContext context)
    {
        foreach (var action in _actions)
        {
            if (!await action(context))
            {
                return false;
            }
        }
        return true;
    }

    private void Add(XElement element, string? protectedHeader)
    {
        if (element.Name.Namespace != XNamespace.None)
        {
            throw new InvalidOperationException("Policy namespaces are not supported.");
        }

        if (HasNonWhitespaceText(element))
        {
            throw new InvalidOperationException("Unexpected policy element content.");
        }

        switch (element.Name.LocalName)
        {
            case "validate-jwt":
            {
                var jwt = ValidateJwtPolicy.Parse(element);
                if (jwt.VariableName is { } variable && !_validatedTokenVariables.Add(variable))
                {
                    throw new InvalidOperationException("Duplicate validated token variable.");
                }
                _actions.Add(jwt.ApplyAsync);
                break;
            }
            case "rate-limit-by-key":
            {
                var limit = RateLimitByKeyPolicy.Parse(element, protectedHeader, _validatedTokenVariables, _clock);
                _actions.Add(limit.ApplyAsync);
                break;
            }
            case "check-header":
            {
                Attributes(element, "name", "failed-check-httpcode", "failed-check-error-message", "ignore-case");
                var name = Header(element);
                var values = Values(element);
                var code = Status(element, "failed-check-httpcode", 403);
                var message = Literal((string?)element.Attribute("failed-check-error-message") ?? "");
                var comparison = Boolean(element, "ignore-case", false)
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                _actions.Add(async context =>
                {
                    var supplied = context.Request.Headers[name];
                    if (supplied.Count > 0 && (values.Length == 0 ||
                        supplied.Any(value => values.Any(expected => string.Equals(expected, value, comparison)))))
                    {
                        return true;
                    }
                    context.Response.StatusCode = code;
                    await context.Response.WriteAsync(message, context.RequestAborted);
                    return false;
                });
                break;
            }
            case "set-header":
            {
                Attributes(element, "name", "exists-action");
                var name = Header(element);
                if (string.Equals(name, protectedHeader, StringComparison.OrdinalIgnoreCase) ||
                    ForbiddenHeader(name))
                {
                    throw new InvalidOperationException("Policy cannot modify a protected or transport header.");
                }
                var action = Required(element, "exists-action");
                var rawValues = ValueTexts(element);
                if ((action == "override" && rawValues.Length == 0) ||
                    (action == "delete" && rawValues.Length != 0) ||
                    action is not ("override" or "delete"))
                {
                    throw new InvalidOperationException("Only header override and delete are supported.");
                }

                // A dynamic identity mapping always produces exactly one trusted value.
                // Never append to, or rely on, a caller-supplied destination header.
                if (action == "override" && rawValues.Length == 1 &&
                    TrustedHeaderExpression.Compile(rawValues[0].Trim(), protectedHeader) is { } source)
                {
                    _actions.Add(context =>
                    {
                        context.Request.Headers.Remove(name);
                        var value = source(context);
                        if (value is null)
                        {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            return Task.FromResult(false);
                        }
                        context.Request.Headers[name] = value;
                        return Task.FromResult(true);
                    });
                    break;
                }

                var values = rawValues.Select(Literal).ToArray();
                _actions.Add(context =>
                {
                    context.Request.Headers.Remove(name);
                    if (action == "override")
                    {
                        context.Request.Headers[name] = values;
                    }
                    return Task.FromResult(true);
                });
                break;
            }
            case "set-backend-service":
            {
                Attributes(element, "base-url");
                Empty(element);
                if (BackendAddress is not null || _actions.Count != 0)
                {
                    throw new InvalidOperationException("Declare one static backend before other inbound policies.");
                }
                BackendAddress = Required(element, "base-url");
                break;
            }
            case "rewrite-uri":
            {
                Attributes(element, "template", "copy-unmatched-params");
                Empty(element);
                var path = Required(element, "template");
                if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) ||
                    path.Contains('?') || path.Contains('{') || path.Contains('}') || path.Contains('#'))
                {
                    throw new InvalidOperationException("Only a literal absolute request path is supported.");
                }
                var keepQuery = Boolean(element, "copy-unmatched-params", true);
                _actions.Add(context =>
                {
                    context.Request.Path = new PathString(path);
                    if (!keepQuery)
                    {
                        context.Request.QueryString = QueryString.Empty;
                    }
                    return Task.FromResult(true);
                });
                break;
            }
            case "return-response":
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
                _actions.Add(async context =>
                {
                    context.Response.StatusCode = code;
                    await context.Response.WriteAsync(message, context.RequestAborted);
                    return false;
                });
                break;
            }
            default:
                throw new InvalidOperationException("Unsupported inbound policy: " + element.Name.LocalName);
        }
    }

    internal static bool ForbiddenHeader(string name) =>
        name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
        new[] { "Host", "Connection", "Content-Length", "Transfer-Encoding", "Upgrade", "Trailer", "TE", "Forwarded", "Proxy-Authorization" }
            .Contains(name, StringComparer.OrdinalIgnoreCase);

    internal static string Header(XElement element)
    {
        var name = Required(element, "name");
        return SyntheticKey.IsHeaderName(name)
            ? name : throw new InvalidOperationException("Invalid policy header name.");
    }

    internal static string[] Values(XElement element) =>
        ValueTexts(element).Select(Literal).ToArray();

    private static string[] ValueTexts(XElement element)
    {
        if (element.Elements().Any(child => child.Name != "value" || child.HasAttributes || child.HasElements))
        {
            throw new InvalidOperationException("Expected value elements.");
        }
        return element.Elements("value").Select(child => child.Value).ToArray();
    }

    internal static string Literal(string value)
    {
        if (value.Contains("@(", StringComparison.Ordinal) || value.Contains("@{", StringComparison.Ordinal) ||
            value.Any(char.IsControl))
        {
            throw new InvalidOperationException("Policy expressions and control characters are not supported.");
        }
        return value;
    }

    internal static string Required(XElement element, string name) =>
        Literal((string?)element.Attribute(name) ??
            throw new InvalidOperationException("Missing required policy attribute: " + name));

    internal static bool Boolean(XElement element, string name, bool fallback) =>
        element.Attribute(name) is not { } attribute ? fallback :
        bool.TryParse(attribute.Value, out var value) ? value :
        throw new InvalidOperationException("Invalid policy boolean attribute.");

    internal static int Status(XElement element, string name, int fallback)
    {
        if (element.Attribute(name) is not { } attribute)
        {
            return fallback is >= 400 and <= 599
                ? fallback : throw new InvalidOperationException("Missing required status.");
        }
        if (!int.TryParse(attribute.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ||
            code is < 400 or > 599)
        {
            throw new InvalidOperationException("Only error response statuses are supported.");
        }
        return code;
    }

    internal static void Attributes(XElement element, params string[] allowed)
    {
        if (element.Attributes().Any(attribute => attribute.Name.Namespace != XNamespace.None ||
            !allowed.Contains(attribute.Name.LocalName, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException("Unsupported policy attribute.");
        }
    }

    internal static bool HasNonWhitespaceText(XElement element) =>
        element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));

    internal static void Empty(XElement element)
    {
        if (element.HasElements || !string.IsNullOrWhiteSpace(element.Value))
        {
            throw new InvalidOperationException("Unexpected policy element content.");
        }
    }
}
