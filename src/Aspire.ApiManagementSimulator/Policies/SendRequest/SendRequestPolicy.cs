using System.Globalization;
using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal sealed class SendRequestPolicy
{
    private readonly Func<PolicyContext, string>? _url;
    private readonly string? _method;
    private readonly Func<PolicyContext, string>? _body;
    private readonly Action<PolicyContext, IHeaderDictionary>[] _headers;
    private readonly Func<PolicyContext, string?>? _identity;
    private readonly string? _variable;
    private readonly bool _ignore, _copy, _oneWay;
    private readonly int _timeout;

    private SendRequestPolicy(Func<PolicyContext, string>? url, string? method, Func<PolicyContext, string>? body,
        Action<PolicyContext, IHeaderDictionary>[] headers, Func<PolicyContext, string?>? identity,
        string? variable, bool ignore, bool copy, bool oneWay, int timeout)
    {
        _url = url; _method = method; _body = body; _headers = headers; _identity = identity;
        _variable = variable; _ignore = ignore; _copy = copy; _oneWay = oneWay; _timeout = timeout;
    }

    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element, PolicyExpressions expressions,
        string? protectedHeader, bool configured, bool identityConfigured, bool oneWay)
    {
        if (!configured) throw new InvalidOperationException("Secondary policy endpoints must be explicitly configured.");
        if (oneWay) Attributes(element, "mode", "timeout");
        else Attributes(element, "mode", "timeout", "ignore-error", "response-variable-name");
        var mode = (string?)element.Attribute("mode") ?? "new";
        if (mode is not ("new" or "copy")) throw new InvalidOperationException("Invalid policy request mode.");
        var copy = mode == "copy";
        var timeoutText = (string?)element.Attribute("timeout") ?? "60";
        if (!int.TryParse(timeoutText, NumberStyles.None, CultureInfo.InvariantCulture, out var timeout) ||
            timeout is < 1 or > 60) throw new InvalidOperationException("Invalid secondary request timeout.");
        var variable = (string?)element.Attribute("response-variable-name");
        if (!oneWay && (variable is null || !ValidateJwtPolicy.IsVariableName(variable)))
            throw new InvalidOperationException("A valid response variable name is required.");
        Func<PolicyContext, string>? url = null, body = null;
        string? method = null;
        Func<PolicyContext, string?>? identity = null;
        var headers = new List<Action<PolicyContext, IHeaderDictionary>>();
        foreach (var child in element.Elements())
        {
            if (child.Name == "set-url" && url is null)
            {
                Attributes(child);
                if (child.HasElements) throw new InvalidOperationException("Unsupported request URL.");
                url = expressions.Text(child.Value);
            }
            else if (child.Name == "set-method" && method is null)
            {
                Attributes(child);
                if (child.HasElements) throw new InvalidOperationException("Unsupported request method.");
                method = child.Value.Trim();
                if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS"))
                    throw new InvalidOperationException("Unsupported policy request method.");
            }
            else if (child.Name == "set-header") headers.Add(SetHeaderPolicy.CompileMutation(child, protectedHeader, expressions));
            else if (child.Name == "set-body" && body is null) body = SetBodyPolicy.CompileText(child, expressions);
            else if (child.Name == "authentication-managed-identity" && identity is null)
                identity = AuthenticationManagedIdentityPolicy.CompileToken(child, expressions, identityConfigured);
            else throw new InvalidOperationException("Unsupported or duplicate secondary request child.");
        }
        if (!copy && (url is null || method is null))
            throw new InvalidOperationException("New policy requests require set-url and set-method.");
        var policy = new SendRequestPolicy(url, method, body, headers.ToArray(), identity, variable,
            Boolean(element, "ignore-error", false), copy, oneWay, timeout);
        return policy.ApplyAsync;
    }

    private async Task<PolicyOutcome> ApplyAsync(HttpContext http)
    {
        var context = PolicyContext.Get(http);
        var services = context.Services ?? throw new InvalidOperationException("Policy request services are unavailable.");
        var url = services.Authorize(_url is null ? context.OriginalUrl : _url(context));
        var method = _method ?? http.Request.Method;
        // A safe simulator subset of copy: copy content negotiation metadata only.
        // Never forward inbound credentials, cookies, or synthetic identity to a side endpoint.
        var headers = new HeaderDictionary();
        if (_copy)
            foreach (var name in new[] { "Accept", "Accept-Language", "Content-Type" })
                if (http.Request.Headers.TryGetValue(name, out var value)) headers[name] = value;
        foreach (var header in _headers) header(context, headers);
        if (_identity?.Invoke(context) is { } token) headers["Authorization"] = token;
        if (_body is null && _copy && context.Section is "inbound" or "backend") await context.CaptureRequestAsync();
        var body = _body is not null ? PolicyBody.FromText(_body(context)).Bytes :
            _copy && context.Section is "inbound" or "backend" ? context.RequestBody?.Bytes : null;
        var request = new PolicyHttpRequest(url, method, headers.ToDictionary(pair => pair.Key,
            pair => pair.Value.Select(value => value ?? "").ToArray(), StringComparer.OrdinalIgnoreCase), body, _timeout);
        if (_oneWay)
        {
            services.Enqueue(request);
            return PolicyOutcome.Continue;
        }
        try
        {
            context.AssignVariable(_variable!, await services.SendAsync(request, http.RequestAborted));
        }
        catch (Exception exception) when (_ignore && !http.RequestAborted.IsCancellationRequested &&
            exception is HttpRequestException or IOException or OperationCanceledException)
        {
            context.AssignVariable(_variable!, null);
        }
        return PolicyOutcome.Continue;
    }
}
