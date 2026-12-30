using System.Xml;
using System.Xml.Linq;
using Aspire.GatewaySimulators;
using Yarp.ReverseProxy.Forwarder;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

// Compiles the supported APIM document once. Each stage and nested choose branch
// uses the same ordered policy pipeline and request-scoped context.
internal sealed class InboundPolicy
{
    private readonly Dictionary<string, PolicyPipeline> _pipelines = new(StringComparer.Ordinal)
    {
        ["inbound"] = new(), ["backend"] = new(), ["outbound"] = new(), ["on-error"] = new()
    };
    private readonly HashSet<string> _validatedTokenVariables = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly string? _signingKeyFile;
    private readonly PolicySettings _settings;
    private readonly PolicyExpressions _expressions;
    private readonly PolicySchemaRegistry _schemas;
    private readonly PolicyServices? _services;
    private bool _requiresRequestBody;
    private int _policyCount;

    private InboundPolicy(TimeProvider clock, string? signingKeyFile, GatewayOptions options, PolicyServices? services)
    {
        _clock = clock;
        _signingKeyFile = signingKeyFile;
        _settings = new PolicySettings(options);
        _expressions = new PolicyExpressions(_settings);
        _schemas = new PolicySchemaRegistry(options);
        _services = services;
    }

    public string? BackendAddress { get; private set; }

    public static InboundPolicy Load(string? path, string? protectedHeader, TimeProvider? clock = null,
        string? signingKeyFile = null, GatewayOptions? options = null, PolicyServices? services = null)
    {
        var policy = new InboundPolicy(clock ?? TimeProvider.System, signingKeyFile, options ?? new(), services);
        if (string.IsNullOrWhiteSpace(path)) return policy;
        using var reader = XmlReader.Create(path, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 64 * 1024
        });
        var root = XDocument.Load(reader).Root;
        if (root is null || root.Name != "policies" || root.HasAttributes || HasNonWhitespaceText(root))
            throw new InvalidOperationException("Expected a policies XML root.");
        if (root.Descendants().Any(element => element.Ancestors().Take(25).Count() > 24))
            throw new InvalidOperationException("Policy nesting limit exceeded.");

        var sections = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in root.Elements())
        {
            if (section.Name.Namespace != XNamespace.None || section.HasAttributes || HasNonWhitespaceText(section) ||
                !sections.Add(section.Name.LocalName) || !policy._pipelines.TryGetValue(section.Name.LocalName, out var pipeline))
                throw new InvalidOperationException("Unsupported or duplicate policy section.");
            policy.Compile(section.Elements(), section.Name.LocalName, pipeline, protectedHeader, nested: false);
        }
        // Conservative capture when a policy validates or reads the request body or uses copy mode.
        policy._requiresRequestBody |= policy._expressions.UsesBody || root.Descendants()
            .Any(element => (string?)element.Attribute("mode") == "copy");
        return policy;
    }

    public async Task<bool> ApplyAsync(HttpContext http)
    {
        var context = PolicyContext.Create(http, _settings, _clock, _services);
        if (_requiresRequestBody) await context.CaptureRequestAsync();
        return await _pipelines["inbound"].ApplyAsync(http);
    }

    // Only buffer when a response lifecycle stage exists. The original inbound-only
    // mode preserves streaming behavior. No proxy response is committed before the
    // outbound/on-error policies have completed.
    internal async Task ExecuteAsync(HttpContext http, Func<Task> forward)
    {
        var context = PolicyContext.Create(http, _settings, _clock, _services);
        var bufferResponse = _pipelines["outbound"].Count > 0 || _pipelines["on-error"].Count > 0;
        var originalBody = http.Response.Body;
        using var buffer = bufferResponse ? new BoundedPolicyStream() : null;
        if (buffer is not null)
        {
            http.Response.Body = buffer;
            context.ResponseIsBuffered = true;
        }

        try
        {
            try
            {
                if (_requiresRequestBody)
                {
                    try { await context.CaptureRequestAsync(); }
                    catch (PolicyBodyLimitException)
                    {
                        http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                        return;
                    }
                }
                if (await _pipelines["inbound"].ApplyAsync(http))
                {
                    context.Section = "backend";
                    if (await _pipelines["backend"].ApplyAsync(http))
                    {
                        await forward();
                        if (http.Features.Get<IForwarderErrorFeature>() is { } forwardError)
                        {
                            context.LastError = new("forward-request", forwardError.Error.ToString(),
                                "Backend forwarding failed.", "backend");
                            if (!http.Response.HasStarted)
                                await HandleErrorAsync(context, buffer, StatusCodes.Status502BadGateway);
                        }
                        else
                        {
                            context.Section = "outbound";
                            if (buffer is not null) context.ResponseBody = new PolicyBody(buffer.ToArray());
                            await _pipelines["outbound"].ApplyAsync(http);
                        }
                    }
                }
                if (context.PolicyRejectionStatus is { } rejection && context.Section != "on-error")
                    await HandleErrorAsync(context, buffer, rejection);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && !http.RequestAborted.IsCancellationRequested)
            {
                // Transport errors and policy failures are not equivalent to a normal
                // backend 4xx/5xx response. Never surface exception messages or data.
                if (http.Response.HasStarted) { http.Abort(); return; }
                context.LastError ??= new("policy", "ExpressionOrExecutionFailure", "Policy execution failed.", context.Section);
                await HandleErrorAsync(context, buffer, StatusCodes.Status500InternalServerError);
            }

            if (buffer is not null && !http.RequestAborted.IsCancellationRequested)
            {
                http.Response.Body = originalBody;
                if (HttpMethods.IsHead(http.Request.Method) || http.Response.StatusCode is 204 or 304)
                {
                    if (http.Response.StatusCode == 204) http.Response.ContentLength = null;
                }
                else
                {
                    // Preserve genuine backend Content-Length if body was unchanged.
                    if (context.ResponseBodyChanged) http.Response.ContentLength = buffer.Length;
                    buffer.Position = 0;
                    await buffer.CopyToAsync(originalBody, http.RequestAborted);
                }
            }
        }
        finally
        {
            if (buffer is not null) http.Response.Body = originalBody;
        }
    }

    private async Task HandleErrorAsync(PolicyContext context, BoundedPolicyStream? buffer, int status)
    {
        var http = context.Http;
        http.Response.Clear();
        if (buffer is not null) { buffer.SetLength(0); buffer.Position = 0; }
        context.ResponseBody = null;
        context.ResponseBodyChanged = true;
        http.Response.StatusCode = status;
        context.Section = "on-error";
        try
        {
            await _pipelines["on-error"].ApplyAsync(http);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && !http.RequestAborted.IsCancellationRequested)
        {
            // Do not recursively execute on-error.
            if (http.Response.HasStarted) { http.Abort(); return; }
            http.Response.Clear();
            if (buffer is not null) { buffer.SetLength(0); buffer.Position = 0; }
            http.Response.StatusCode = StatusCodes.Status500InternalServerError;
        }
    }

    private void Compile(IEnumerable<XElement> nodes, string section, PolicyPipeline pipeline,
        string? protectedHeader, bool nested)
    {
        foreach (var element in nodes)
        {
            if (!nested && element.Name == "base" && !element.HasAttributes && !element.HasElements &&
                string.IsNullOrWhiteSpace(element.Value)) continue;
            if (++_policyCount > 256 || element.Name.Namespace != XNamespace.None ||
                element.Name.LocalName != "set-body" && HasNonWhitespaceText(element))
                throw new InvalidOperationException("Unsupported policy content or policy limit exceeded.");
            var response = section is "outbound" or "on-error";
            switch (element.Name.LocalName)
            {
                case "validate-jwt" when section == "inbound":
                {
                    var jwt = ValidateJwtPolicy.Parse(element, _signingKeyFile);
                    if (jwt.VariableName is { } variable && !_validatedTokenVariables.Add(variable))
                        throw new InvalidOperationException("Duplicate validated token variable.");
                    pipeline.Add("validate-jwt", jwt.ApplyAsync);
                    break;
                }
                case "rate-limit-by-key" when section == "inbound":
                {
                    var limit = RateLimitByKeyPolicy.Parse(element, protectedHeader, _validatedTokenVariables, _clock);
                    pipeline.Add("rate-limit-by-key", limit.ApplyAsync);
                    break;
                }
                case "validate-content" when section != "backend":
                    if (!response) _requiresRequestBody = true;
                    pipeline.Add("validate-content", ValidateContentPolicy.Compile(element, _schemas, response));
                    break;
                case "check-header" when !response:
                    pipeline.Add("check-header", CheckHeaderPolicy.Compile(element));
                    break;
                case "set-header":
                    pipeline.Add("set-header", SetHeaderPolicy.Compile(element, protectedHeader, _expressions, response));
                    break;
                case "set-backend-service" when section == "inbound" && !nested:
                    if (BackendAddress is not null || pipeline.Count != 0)
                        throw new InvalidOperationException("Declare one static backend before other inbound policies.");
                    BackendAddress = SetBackendServicePolicy.Parse(element);
                    break;
                case "rewrite-uri" when !response:
                    pipeline.Add("rewrite-uri", RewriteUriPolicy.Compile(element));
                    break;
                case "return-response":
                    pipeline.Add("return-response", ReturnResponsePolicy.Compile(element, _expressions));
                    break;
                case "set-variable":
                    pipeline.Add("set-variable", SetVariablePolicy.Compile(element, _expressions));
                    break;
                case "choose":
                    pipeline.Add("choose", ChoosePolicy.Compile(element, _expressions, children =>
                    {
                        var branch = new PolicyPipeline();
                        Compile(children, section, branch, protectedHeader, nested: true);
                        return branch;
                    }));
                    break;
                case "set-body":
                    pipeline.Add("set-body", SetBodyPolicy.Compile(element, _expressions, response));
                    break;
                case "set-status" when response:
                    pipeline.Add("set-status", SetStatusPolicy.Compile(element));
                    break;
                case "send-request":
                    pipeline.Add("send-request", SendRequestPolicy.Compile(element, _expressions, protectedHeader,
                        _services?.HasDestinations == true, _services?.HasIdentity == true, oneWay: false));
                    break;
                case "send-one-way-request":
                    pipeline.Add("send-one-way-request", SendOneWayRequestPolicy.Compile(element, _expressions, protectedHeader,
                        _services?.HasDestinations == true, _services?.HasIdentity == true));
                    break;
                case "authentication-managed-identity" when !response:
                    pipeline.Add("authentication-managed-identity", AuthenticationManagedIdentityPolicy.Compile(element,
                        _expressions, _services?.HasIdentity == true));
                    break;
                default:
                    throw new InvalidOperationException("Unsupported policy or policy section.");
            }
        }
    }
}
