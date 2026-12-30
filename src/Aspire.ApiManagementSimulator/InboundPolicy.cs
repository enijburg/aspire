using System.Xml;
using System.Xml.Linq;
using Aspire.GatewaySimulators;
using Yarp.ReverseProxy.Forwarder;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

// Compiles global and operation policy documents once. Slices own policy logic;
// the document owns scope composition, stage ordering and response finalization.
internal sealed class InboundPolicy
{
    private static readonly string[] Sections = ["inbound", "backend", "outbound", "on-error"];
    private readonly Dictionary<string, PolicyPipeline> _pipelines = NewScope();
    private readonly HashSet<string> _validatedTokenVariables = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly string? _signingKeyFile;
    private readonly PolicySettings _settings;
    private readonly PolicyExpressions _expressions;
    private readonly PolicySchemaRegistry _schemas;
    private readonly PolicyServices? _services;
    private readonly PolicyOperationResolver _operations = new();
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

    private static Dictionary<string, PolicyPipeline> NewScope() =>
        Sections.ToDictionary(section => section, _ => new PolicyPipeline(), StringComparer.Ordinal);

    public static InboundPolicy Load(string? path, string? protectedHeader, TimeProvider? clock = null,
        string? signingKeyFile = null, GatewayOptions? options = null, PolicyServices? services = null)
    {
        options ??= new();
        var policy = new InboundPolicy(clock ?? TimeProvider.System, signingKeyFile, options, services);
        policy.CompileScope(path, policy._pipelines, protectedHeader, parent: null, inheritedTokens: []);
        var inheritedTokens = policy._validatedTokenVariables.ToArray();
        foreach (var (id, operation) in options.PolicyOperations)
        {
            var scope = NewScope();
            policy._validatedTokenVariables.Clear();
            policy.CompileScope(operation.PolicyFile, scope, protectedHeader, policy._pipelines, inheritedTokens);
            policy._operations.Add(id, operation, scope, options.RoutePrefix);
        }
        return policy;
    }

    private void CompileScope(string? path, Dictionary<string, PolicyPipeline> scope, string? protectedHeader,
        IReadOnlyDictionary<string, PolicyPipeline>? parent, string[] inheritedTokens)
    {
        var declared = new Dictionary<string, XElement>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(path))
        {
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
            foreach (var section in root.Elements())
                if (section.Name.Namespace != XNamespace.None || section.HasAttributes || HasNonWhitespaceText(section) ||
                    !scope.ContainsKey(section.Name.LocalName) || !declared.TryAdd(section.Name.LocalName, section))
                    throw new InvalidOperationException("Unsupported or duplicate policy section.");
        }
        _policyCount = 0;
        foreach (var section in Sections)
        {
            if (!declared.TryGetValue(section, out var document))
            {
                if (parent is not null)
                {
                    scope[section] = parent[section];
                    if (section == "inbound") _validatedTokenVariables.UnionWith(inheritedTokens);
                }
                continue;
            }
            // Do not accidentally omit or defer inherited ingress safeguards.
            if (parent is not null && (section is "inbound" or "backend") && parent[section].Count > 0 &&
                document.Elements().FirstOrDefault()?.Name != "base")
                throw new InvalidOperationException("Operation inbound/backend policies must start with base when a parent exists.");
            var hasBase = false;
            foreach (var node in document.Elements())
            {
                if (node.Name == "base")
                {
                    if (hasBase || node.HasAttributes || node.HasElements || !string.IsNullOrWhiteSpace(node.Value))
                        throw new InvalidOperationException("Invalid or duplicate base policy.");
                    hasBase = true;
                    if (parent is not null)
                    {
                        var inherited = parent[section];
                        if (section == "inbound")
                        {
                            if (_validatedTokenVariables.Overlaps(inheritedTokens))
                                throw new InvalidOperationException("Duplicate inherited validated token variable.");
                            _validatedTokenVariables.UnionWith(inheritedTokens);
                        }
                        scope[section].Add("base", inherited.ApplyAsync, mayReadRequestBody: inherited.MayReadRequestBody);
                    }
                }
                else Compile([node], section, scope[section], protectedHeader, nested: false, operation: parent is not null);
            }
        }
    }

    private IReadOnlyDictionary<string, PolicyPipeline>? Resolve(PolicyContext context)
    {
        if (!_operations.IsConfigured) return _pipelines;
        var match = _operations.Resolve(context.Http.Request);
        if (match is null) return null;
        context.OperationId = match.Id;
        context.MatchedParameters = match.Parameters;
        return match.Pipelines;
    }

    // Test/standalone inbound execution surface; typed outcomes are used by slices.
    public async Task<bool> ApplyAsync(HttpContext http)
    {
        var context = PolicyContext.Create(http, _settings, _clock, _services);
        var scope = Resolve(context);
        var result = scope is null ? OperationNotFound(context) : await scope["inbound"].ApplyAsync(http);
        if (result.Flow == PolicyFlow.Reject) await HandleErrorAsync(context, scope ?? _pipelines, result);
        return result.Flow == PolicyFlow.Continue;
    }

    private static PolicyOutcome OperationNotFound(PolicyContext context) =>
        PolicyOutcome.Reject(context, 404, "configuration", "OperationNotFound", "No configured operation matched.");

    internal async Task ExecuteAsync(HttpContext http, Func<Task> forward)
    {
        var context = PolicyContext.Create(http, _settings, _clock, _services);
        var resolved = Resolve(context);
        var scope = resolved ?? _pipelines;
        var bufferResponse = scope["outbound"].Count > 0 || scope["on-error"].Count > 0;
        var originalBody = http.Response.Body;
        using var buffer = bufferResponse ? new BoundedPolicyStream() : null;
        if (buffer is not null)
        {
            http.Response.Body = buffer;
            context.ResponseIsBuffered = true;
        }

        try
        {
            PolicyOutcome result;
            try
            {
                result = resolved is null ? OperationNotFound(context) : await scope["inbound"].ApplyAsync(http);
                if (result.Flow == PolicyFlow.Continue)
                {
                    context.Section = "backend";
                    result = await scope["backend"].ApplyAsync(http);
                    if (result.Flow == PolicyFlow.Continue)
                    {
                        // A possible post-forward body read must not eagerly consume or
                        // reject an otherwise valid streaming request.
                        if (scope["outbound"].MayReadRequestBody || scope["on-error"].MayReadRequestBody)
                            context.PrepareForwardCapture();
                        await forward();
                        if (http.Features.Get<IForwarderErrorFeature>() is { } forwardError)
                            result = PolicyOutcome.Reject(context, 502, "forward-request", forwardError.Error.ToString(),
                                "Backend forwarding failed.");
                        else
                        {
                            context.Section = "outbound";
                            if (buffer is not null) context.ResponseBody = new PolicyBody(buffer.ToArray());
                            result = await scope["outbound"].ApplyAsync(http);
                        }
                    }
                }
            }
            catch (PolicyBodyLimitException)
            {
                result = PolicyOutcome.Reject(context, 413, "request-body", "BodyLimitExceeded", "Policy body limit exceeded.");
            }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
            {
                result = PolicyOutcome.Reject(context, 502, "policy", "Timeout", "Policy execution timed out.");
            }
            catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
            {
                result = PolicyOutcome.Reject(context, 500, "policy", "ExpressionOrExecutionFailure", "Policy execution failed.");
            }

            if (result.Flow == PolicyFlow.Reject && !await HandleErrorAsync(context, scope, result)) return;
            if (buffer is not null && !http.RequestAborted.IsCancellationRequested)
            {
                http.Response.Body = originalBody;
                if (HttpMethods.IsHead(http.Request.Method) || http.Response.StatusCode is 204 or 304)
                {
                    if (http.Response.StatusCode == 204) http.Response.ContentLength = null;
                }
                else
                {
                    if (context.ResponseBodyChanged) http.Response.ContentLength = buffer.Length;
                    buffer.Position = 0;
                    await buffer.CopyToAsync(originalBody, http.RequestAborted);
                }
            }
        }
        finally
        {
            context.FinishForwardCapture();
            if (buffer is not null) http.Response.Body = originalBody;
        }
    }

    private static async Task<bool> HandleErrorAsync(PolicyContext context, IReadOnlyDictionary<string, PolicyPipeline> scope,
        PolicyOutcome failure)
    {
        var http = context.Http;
        if (http.Response.HasStarted) { http.Abort(); return false; }
        await context.ApplyRejectionAsync(failure);
        context.Section = "on-error";
        var result = await scope["on-error"].ApplyAsync(http);
        if (result.Flow == PolicyFlow.Reject)
        {
            if (http.Response.HasStarted) { http.Abort(); return false; }
            // Never recurse or let a failed error handler replace the original
            // authentication/throttling response or its required headers.
            await context.ApplyRejectionAsync(result.Error is { Source: "validate-content", Reason: not ("PolicyExecutionFailure" or "BodyLimitExceeded") }
                ? result : failure);
        }
        if (http.Response.StatusCode == failure.Status && failure.Headers is { } requiredHeaders)
            foreach (var (name, value) in requiredHeaders)
                if (!http.Response.Headers.ContainsKey(name)) http.Response.Headers[name] = value;
        return true;
    }

    private void Compile(IEnumerable<XElement> nodes, string section, PolicyPipeline pipeline,
        string? protectedHeader, bool nested, bool operation)
    {
        foreach (var element in nodes)
        {
            if (++_policyCount > 256 || element.Name.Namespace != XNamespace.None ||
                element.Name.LocalName != "set-body" && HasNonWhitespaceText(element))
                throw new InvalidOperationException("Unsupported policy content or policy limit exceeded.");
            var response = section is "outbound" or "on-error";
            void Add(string name, Func<HttpContext, Task<PolicyOutcome>> execute, bool mayReadRequestBody = false) =>
                pipeline.Add(name, execute, _expressions.TakeRequestBodyRequirement(), mayReadRequestBody);
            switch (element.Name.LocalName)
            {
                case "validate-jwt" when section == "inbound":
                {
                    var jwt = ValidateJwtPolicy.Parse(element, _signingKeyFile);
                    if (jwt.VariableName is { } variable && !_validatedTokenVariables.Add(variable))
                        throw new InvalidOperationException("Duplicate validated token variable.");
                    Add("validate-jwt", jwt.ApplyAsync);
                    break;
                }
                case "rate-limit-by-key" when section == "inbound":
                {
                    var limit = RateLimitByKeyPolicy.Parse(element, protectedHeader, _validatedTokenVariables, _clock);
                    Add("rate-limit-by-key", limit.ApplyAsync);
                    break;
                }
                case "validate-content" when section != "backend":
                    Add("validate-content", ValidateContentPolicy.Compile(element, _schemas, response));
                    break;
                case "check-header" when !response:
                    Add("check-header", CheckHeaderPolicy.Compile(element));
                    break;
                case "set-header":
                    Add("set-header", SetHeaderPolicy.Compile(element, protectedHeader, _expressions, response));
                    break;
                case "set-backend-service" when section == "inbound" && !nested && !operation:
                    if (BackendAddress is not null || pipeline.Count != 0)
                        throw new InvalidOperationException("Declare one static backend before other inbound policies.");
                    BackendAddress = SetBackendServicePolicy.Parse(element);
                    break;
                case "rewrite-uri" when !response:
                    Add("rewrite-uri", RewriteUriPolicy.Compile(element));
                    break;
                case "return-response":
                    Add("return-response", ReturnResponsePolicy.Compile(element, _expressions, protectedHeader));
                    break;
                case "set-variable":
                    Add("set-variable", SetVariablePolicy.Compile(element, _expressions));
                    break;
                case "choose":
                {
                    var choose = ChoosePolicy.Compile(element, _expressions, children =>
                    {
                        var branch = new PolicyPipeline();
                        Compile(children, section, branch, protectedHeader, nested: true, operation);
                        return branch;
                    }, out var mayRead);
                    Add("choose", choose, mayRead);
                    break;
                }
                case "set-body":
                    Add("set-body", SetBodyPolicy.Compile(element, _expressions, response));
                    break;
                case "set-status" when response:
                    Add("set-status", SetStatusPolicy.Compile(element));
                    break;
                case "send-request":
                    Add("send-request", SendRequestPolicy.Compile(element, _expressions, protectedHeader,
                        _services?.HasDestinations == true, _services?.HasIdentity == true, oneWay: false));
                    break;
                case "send-one-way-request":
                    Add("send-one-way-request", SendOneWayRequestPolicy.Compile(element, _expressions, protectedHeader,
                        _services?.HasDestinations == true, _services?.HasIdentity == true));
                    break;
                case "authentication-managed-identity" when !response:
                    Add("authentication-managed-identity", AuthenticationManagedIdentityPolicy.Compile(element,
                        _expressions, _services?.HasIdentity == true));
                    break;
                default:
                    throw new InvalidOperationException("Unsupported policy or policy section.");
            }
        }
    }
}
