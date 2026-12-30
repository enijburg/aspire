using System.Xml.Linq;
using Aspire.GatewaySimulators;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

// Compiles global and operation policy documents once. Slices own policy logic;
// the document owns scope composition, stage ordering and response finalization.
internal sealed class PolicyDocument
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
    private readonly PolicyFragmentRegistry _fragments;
    private readonly GatewayOptions _options;
    private readonly Dictionary<string, PolicyApiOptions> _operationApis = new(StringComparer.OrdinalIgnoreCase);
    private string _scopeName = "global";
    private int _policyCount;

    private PolicyDocument(TimeProvider clock, string? signingKeyFile, GatewayOptions options, PolicyServices? services)
    {
        _options = options;
        _fragments = new PolicyFragmentRegistry(options);
        _clock = clock;
        _signingKeyFile = signingKeyFile;
        _settings = new PolicySettings(options);
        _expressions = new PolicyExpressions(_settings);
        _schemas = new PolicySchemaRegistry(options);
        _services = services;
    }

    internal string? BackendAddress { get; private set; }
    internal PolicySettings Settings => _settings;
    internal TimeProvider Clock => _clock;
    internal PolicyServices? Services => _services;
    internal IReadOnlyDictionary<string, PolicyPipeline> Global => _pipelines;

    internal IReadOnlyDictionary<string, PolicyPipeline>? Resolve(PolicyContext context)
    {
        if (!_operations.IsConfigured) return _pipelines;
        var match = _operations.Resolve(context.Http.Request);
        if (match is null) return null;
        context.OperationId = match.Id;
        context.MatchedParameters = match.Parameters;
        if (_operationApis.TryGetValue(match.Id, out var api))
        {
            context.ApiId = _options.PolicyOperations[match.Id].ApiId;
            context.ProductId = api.ProductId;
            context.BackendId = api.BackendId;
        }
        return match.Pipelines;
    }

    internal IEnumerable<string> Describe() => _operations.IsConfigured ? _operations.Describe() :
        _pipelines.Select(pair => $"global/{pair.Key}: {pair.Value.Describe()}");

    private static Dictionary<string, PolicyPipeline> NewScope() =>
        Sections.ToDictionary(section => section, _ => new PolicyPipeline(), StringComparer.Ordinal);

    internal static PolicyDocument Load(string? path, string? protectedHeader, TimeProvider? clock = null,
        string? signingKeyFile = null, GatewayOptions? options = null, PolicyServices? services = null)
    {
        options ??= new();
        var policy = new PolicyDocument(clock ?? TimeProvider.System, signingKeyFile, options, services);
        if (options.PolicyApis.Count > 64 || options.PolicyProducts.Count > 64 || options.PolicyBackends.Count > 64)
            throw new InvalidOperationException("Policy registration limit exceeded.");
        foreach (var id in options.PolicyBackends.Keys) PolicyFragmentRegistry.ValidateId(id);
        var global = policy.CompileRegistration(path, "global", null, protectedHeader);
        policy._pipelines.Clear();
        foreach (var pair in global.Pipelines) policy._pipelines.Add(pair.Key, pair.Value);
        var products = new Dictionary<string, CompiledScope>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, file) in options.PolicyProducts)
        {
            PolicyFragmentRegistry.ValidateId(id);
            products.Add(id, policy.CompileRegistration(file, "product:" + id, global, protectedHeader));
        }
        var apis = new Dictionary<string, CompiledScope>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, api) in options.PolicyApis)
        {
            PolicyFragmentRegistry.ValidateId(id);
            if (!PolicyOperationResolver.ValidPrefix(api.PathPrefix, options.RoutePrefix) ||
                api.BackendId is not null && !options.PolicyBackends.ContainsKey(api.BackendId) ||
                !options.PolicyOperations.Values.Any(op => string.Equals(op.ApiId, id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Invalid API prefix, backend or missing API operations.");
            var parent = api.ProductId is null ? global : products.TryGetValue(api.ProductId, out var product)
                ? product : throw new InvalidOperationException("Unknown API product.");
            apis.Add(id, policy.CompileRegistration(api.PolicyFile, "api:" + id, parent, protectedHeader));
        }
        foreach (var (id, operation) in options.PolicyOperations)
        {
            var parent = global;
            var prefix = options.RoutePrefix;
            if (operation.ApiId is { } apiId)
            {
                if (!apis.TryGetValue(apiId, out var apiScope) || !options.PolicyApis.TryGetValue(apiId, out var api))
                    throw new InvalidOperationException("Unknown operation API.");
                parent = apiScope;
                prefix = api.PathPrefix;
                policy._operationApis.Add(id, api);
            }
            else if (apis.Count > 0) throw new InvalidOperationException("Operations must specify an API when API scopes are registered.");
            var scope = policy.CompileRegistration(operation.PolicyFile, "operation:" + id, parent, protectedHeader);
            policy._operations.Add(id, operation, scope.Pipelines, prefix);
        }
        return policy;
    }

    private sealed record CompiledScope(Dictionary<string, PolicyPipeline> Pipelines, string[] Tokens);

    private CompiledScope CompileRegistration(string? path, string name, CompiledScope? parent, string? protectedHeader)
    {
        _scopeName = name;
        _validatedTokenVariables.Clear();
        var scope = NewScope();
        CompileScope(path, scope, protectedHeader, parent?.Pipelines, parent?.Tokens ?? []);
        return new(scope, _validatedTokenVariables.ToArray());
    }

    private void CompileScope(string? path, Dictionary<string, PolicyPipeline> scope, string? protectedHeader,
        IReadOnlyDictionary<string, PolicyPipeline>? parent, string[] inheritedTokens)
    {
        var declared = new Dictionary<string, XElement>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(path))
        {
            var root = PolicyFragmentRegistry.Read(path);
            if (root.Name != "policies" || root.HasAttributes || HasNonWhitespaceText(root))
                throw new InvalidOperationException("Expected a policies XML root.");
            _fragments.Expand(root);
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
                throw new InvalidOperationException("Child inbound/backend policies must start with base when a parent exists.");
            var hasBase = false;
            foreach (var node in document.Elements())
            {
                if (node.Name == "base")
                {
                    if (section == "backend" && scope[section].HasForward) throw new InvalidOperationException("Forward-request must be the final backend policy.");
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
                        scope[section].Add("base", inherited.ApplyAsync, mayReadRequestBody: inherited.MayReadRequestBody,
                            requiresResponseBuffer: inherited.RequiresResponseBuffer, inherited: inherited,
                            location: new PolicyLocation(_scopeName, PathOf(node), null));
                    }
                }
                else Compile([node], section, scope[section], protectedHeader, nested: false, operation: parent is not null);
            }
        }
    }

    private static string PathOf(XElement element) => string.Join("/", element.AncestorsAndSelf().Reverse()
        .Where(node => node.Name != "policies")
        .Select(node => node.Name.LocalName + "[" + (node.ElementsBeforeSelf(node.Name).Count() + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + "]"));

    private void Compile(IEnumerable<XElement> nodes, string section, PolicyPipeline pipeline,
        string? protectedHeader, bool nested, bool operation)
    {
        foreach (var element in nodes)
        {
            if (++_policyCount > 256 || element.Name.Namespace != XNamespace.None ||
                element.Name.LocalName != "set-body" && HasNonWhitespaceText(element))
                throw new InvalidOperationException("Unsupported policy content or policy limit exceeded.");
            if (section == "backend" && pipeline.HasForward) throw new InvalidOperationException("Forward-request must be the final backend policy.");
            var response = section is "outbound" or "on-error";
            var id = (string?)element.Attribute("id");
            if (id is not null) PolicyFragmentRegistry.ValidateId(id);
            var location = new PolicyLocation(_scopeName, PathOf(element), id);
            var parsedElement = new XElement(element);
            parsedElement.Attribute("id")?.Remove();
            void Add(string name, Func<HttpContext, Task<PolicyOutcome>> execute, bool mayReadRequestBody = false,
                bool responseBuffer = false, IReadOnlyList<PolicyPipeline>? branches = null)
            {
                var requestBody = _expressions.TakeRequestBodyRequirement();
                var responseBody = _expressions.TakeResponseBodyRequirement();
                pipeline.Add(name, execute, requestBody, mayReadRequestBody, responseBuffer || responseBody, location, branches: branches);
            }
            switch (element.Name.LocalName)
            {
                case "validate-jwt" when section == "inbound":
                {
                    var jwt = ValidateJwtPolicy.Parse(parsedElement, _signingKeyFile);
                    if (jwt.VariableName is { } variable && !_validatedTokenVariables.Add(variable))
                        throw new InvalidOperationException("Duplicate validated token variable.");
                    Add("validate-jwt", jwt.ApplyAsync);
                    break;
                }
                case "rate-limit-by-key" when section == "inbound":
                {
                    var limit = RateLimitByKeyPolicy.Parse(parsedElement, protectedHeader, _validatedTokenVariables, _clock);
                    Add("rate-limit-by-key", limit.ApplyAsync);
                    break;
                }
                case "validate-content" when section != "backend":
                    Add("validate-content", ValidateContentPolicy.Compile(parsedElement, _schemas, response), responseBuffer: response);
                    break;
                case "check-header" when !response:
                    Add("check-header", CheckHeaderPolicy.Compile(parsedElement));
                    break;
                case "set-header":
                    Add("set-header", SetHeaderPolicy.Compile(parsedElement, protectedHeader, _expressions, response));
                    break;
                case "set-backend-service" when !response && element.Attribute("backend-id") is not null:
                    Add("set-backend-service", SetBackendServicePolicy.CompileNamed(parsedElement, _options, _expressions));
                    break;
                case "forward-request" when section == "backend" && !nested:
                    Add("forward-request", ForwardRequestPolicy.Compile(parsedElement, _options.BackendTimeoutSeconds));
                    break;
                case "set-backend-service" when section == "inbound" && !nested && !operation:
                    if (BackendAddress is not null || pipeline.Count != 0)
                        throw new InvalidOperationException("Declare one static backend before other inbound policies.");
                    BackendAddress = SetBackendServicePolicy.Parse(parsedElement);
                    break;
                case "rewrite-uri" when !response:
                    Add("rewrite-uri", RewriteUriPolicy.Compile(parsedElement));
                    break;
                case "return-response":
                    Add("return-response", ReturnResponsePolicy.Compile(parsedElement, _expressions, protectedHeader), responseBuffer: response);
                    break;
                case "set-variable":
                    Add("set-variable", SetVariablePolicy.Compile(parsedElement, _expressions));
                    break;
                case "choose":
                {
                    var choose = ChoosePolicy.Compile(element, _expressions, children =>
                    {
                        var branch = new PolicyPipeline();
                        Compile(children, section, branch, protectedHeader, nested: true, operation);
                        return branch;
                    }, out var mayRead, out var responseBuffer, out var branches);
                    Add("choose", choose, mayRead, responseBuffer, branches);
                    break;
                }
                case "set-body":
                    Add("set-body", SetBodyPolicy.Compile(parsedElement, _expressions, response), responseBuffer: response);
                    break;
                case "set-status" when response:
                    Add("set-status", SetStatusPolicy.Compile(parsedElement), responseBuffer: true);
                    break;
                case "send-request":
                    Add("send-request", SendRequestPolicy.Compile(parsedElement, _expressions, protectedHeader,
                        _services?.HasDestinations == true, _services?.HasIdentity == true, oneWay: false));
                    break;
                case "send-one-way-request":
                    Add("send-one-way-request", SendOneWayRequestPolicy.Compile(parsedElement, _expressions, protectedHeader,
                        _services?.HasDestinations == true, _services?.HasIdentity == true));
                    break;
                case "authentication-managed-identity" when !response:
                    Add("authentication-managed-identity", AuthenticationManagedIdentityPolicy.Compile(parsedElement,
                        _expressions, _services?.HasIdentity == true));
                    break;
                default:
                    throw new InvalidOperationException("Unsupported policy or policy section.");
            }
        }
    }
}
