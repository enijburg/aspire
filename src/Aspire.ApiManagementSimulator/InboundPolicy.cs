using System.Xml;
using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

// Deliberately small, strict APIM policy subset; no general expression evaluation.
internal sealed class InboundPolicy
{
    private readonly PolicyPipeline _pipeline = new();

    private readonly HashSet<string> _validatedTokenVariables = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly string? _signingKeyFile;

    private InboundPolicy(TimeProvider clock, string? signingKeyFile)
    {
        _clock = clock;
        _signingKeyFile = signingKeyFile;
    }

    public string? BackendAddress { get; private set; }

    public static InboundPolicy Load(string? path, string? protectedHeader, TimeProvider? clock = null, string? signingKeyFile = null)
    {
        var policy = new InboundPolicy(clock ?? TimeProvider.System, signingKeyFile);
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

    public Task<bool> ApplyAsync(HttpContext context) => _pipeline.ApplyAsync(context);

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
                var jwt = ValidateJwtPolicy.Parse(element, _signingKeyFile);
                if (jwt.VariableName is { } variable && !_validatedTokenVariables.Add(variable))
                {
                    throw new InvalidOperationException("Duplicate validated token variable.");
                }
                _pipeline.Add("validate-jwt", jwt.ApplyAsync);
                break;
            }
            case "rate-limit-by-key":
            {
                var limit = RateLimitByKeyPolicy.Parse(element, protectedHeader, _validatedTokenVariables, _clock);
                _pipeline.Add("rate-limit-by-key", limit.ApplyAsync);
                break;
            }
            case "check-header":
                _pipeline.Add("check-header", CheckHeaderPolicy.Compile(element));
                break;
            case "set-header":
                _pipeline.Add("set-header", SetHeaderPolicy.Compile(element, protectedHeader));
                break;
            case "set-backend-service":
                if (BackendAddress is not null || _pipeline.Count != 0)
                {
                    throw new InvalidOperationException("Declare one static backend before other inbound policies.");
                }
                BackendAddress = SetBackendServicePolicy.Parse(element);
                break;
            case "rewrite-uri":
                _pipeline.Add("rewrite-uri", RewriteUriPolicy.Compile(element));
                break;
            case "return-response":
                _pipeline.Add("return-response", ReturnResponsePolicy.Compile(element));
                break;
            default:
                throw new InvalidOperationException("Unsupported inbound policy: " + element.Name.LocalName);
        }
    }
}
