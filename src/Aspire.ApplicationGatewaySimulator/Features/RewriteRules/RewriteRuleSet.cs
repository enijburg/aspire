using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.ForwardedHeaders;
using Aspire.ApplicationGatewaySimulator.Features.Listeners;
using Aspire.GatewaySimulators;

namespace Aspire.ApplicationGatewaySimulator.Features.RewriteRules;

internal sealed class RewriteRuleSet
{
    private readonly CompiledRule[] _rules;
    internal IEnumerable<string> CertificateHeaders => _rules.SelectMany(rule =>
        rule.Rule.RequestHeaders.Where(header => header.Value?.Contains("var_client_certificate", StringComparison.OrdinalIgnoreCase) == true ||
                rule.Rule.Conditions.Any(condition => condition.Variable.StartsWith("var_client_certificate", StringComparison.OrdinalIgnoreCase)))
            .Select(header => header.Key));
    internal bool RewritesUrl => _rules.Any(rule => rule.Rule.Path is not null || rule.Rule.Query is not null);
    internal bool Reevaluates => _rules.Any(rule => rule.Rule.ReevaluatePathMap);

    private RewriteRuleSet(CompiledRule[] rules) => _rules = rules;

    internal static RewriteRuleSet Load(string file, string? syntheticHeader)
    {
        var definition = JsonSerializer.Deserialize<RewriteDefinition>(File.ReadAllText(file), GatewayConfiguration.JsonOptions)
            ?? throw new InvalidOperationException("Empty rewrite definition.");
        return Compile(definition, syntheticHeader);
    }

    internal static RewriteRuleSet Compile(RewriteDefinition definition, string? syntheticHeader)
    {
        ConfigurationValidation.Require(definition.Rules.Select(rule => rule.Sequence).Distinct().Count() ==
            definition.Rules.Length, "Rewrite sequence numbers must be unique.");
        return new(definition.Rules.OrderBy(rule => rule.Sequence).Select(rule =>
        {
            ConfigurationValidation.Require(rule.Sequence >= 0 &&
                (rule.Path is null || rule.Path.StartsWith('/')) &&
                (!rule.ReevaluatePathMap || rule.Path is not null), "Invalid rewrite rule.");
            var requestActions = rule.RequestHeaders.Count > 0 || rule.Path is not null || rule.Query is not null;
            ConfigurationValidation.Require(!requestActions ||
                rule.Conditions.All(condition => !condition.Variable.StartsWith("http_resp_", StringComparison.OrdinalIgnoreCase)),
                "Response conditions cannot control request actions.");
            foreach (var (header, _) in rule.RequestHeaders.Concat(rule.ResponseHeaders))
            {
                ConfigurationValidation.Require(SyntheticKey.IsHeaderName(header) &&
                    !string.Equals(header, "X-AppGW-Trace-Id", StringComparison.OrdinalIgnoreCase) && !string.Equals(header, syntheticHeader, StringComparison.OrdinalIgnoreCase) &&
                    !RestrictedHeaders.Contains(header), "Rewrite targets a protected or invalid header.");
            }
            foreach (var value in rule.RequestHeaders.Values.Concat(rule.ResponseHeaders.Values).Append(rule.Path).Append(rule.Query))
            {
                if (value is null) continue;
                foreach (System.Text.RegularExpressions.Match token in Template.Matches(value))
                {
                    var name = token.Groups[1].Value;
                    ConfigurationValidation.Require(IsVariable(name) ||
                        rule.Conditions.Any(condition => name.StartsWith(condition.Variable + "_", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(name[(condition.Variable.Length + 1)..], out _)), "Unsupported rewrite template variable.");
                }
            }
            return new CompiledRule(rule, rule.Conditions.Select(condition =>
            {
                ConfigurationValidation.Require(IsVariable(condition.Variable), "Unsupported rewrite variable.");
                // NonBacktracking prevents backtracking attacks; unsupported constructs fail at startup.
                var pattern = new Regex(condition.Pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant |
                    (condition.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None), TimeSpan.FromMilliseconds(100));
                return new CompiledCondition(condition, pattern);
            }).ToArray());
        }).ToArray());
    }

    internal bool ApplyRequest(HttpContext context, OriginalRequest original, ConnectionState state, X509Certificate2? certificate)
    {
        var reevaluate = false;
        foreach (var compiled in _rules)
        {
            var rule = compiled.Rule;
            if (rule.RequestHeaders.Count == 0 && rule.Path is null && rule.Query is null) continue;
            if (!Match(compiled, context, original, state, certificate, out var captures)) continue;
            foreach (var (header, value) in rule.RequestHeaders)
                SetHeader(context.Request.Headers, header, Expand(value, context, original, state, certificate, captures));
            if (rule.Path is not null)
            {
                var path = Expand(rule.Path, context, original, state, certificate, captures);
                if (!ConfigurationValidation.ValidPath(path)) throw new InvalidOperationException("Invalid rewritten path.");
                context.Request.Path = new PathString(path!);
            }
            if (rule.Query is not null)
            {
                var query = Expand(rule.Query, context, original, state, certificate, captures)!;
                if (query.Any(c => c == '#' || char.IsControl(c))) throw new InvalidOperationException("Invalid rewritten query.");
                context.Request.QueryString = string.IsNullOrEmpty(query) ? QueryString.Empty :
                    new QueryString(query.StartsWith('?') ? query : "?" + query);
            }
            reevaluate |= rule.ReevaluatePathMap;
        }
        return reevaluate;
    }

    internal void ApplyResponse(HttpContext context, OriginalRequest original, ConnectionState state, X509Certificate2? certificate)
    {
        foreach (var compiled in _rules)
        {
            if (compiled.Rule.ResponseHeaders.Count == 0 ||
                !Match(compiled, context, original, state, certificate, out var captures)) continue;
            foreach (var (header, value) in compiled.Rule.ResponseHeaders)
                SetHeader(context.Response.Headers, header, Expand(value, context, original, state, certificate, captures));
        }
    }

    private static bool Match(CompiledRule rule, HttpContext context, OriginalRequest original,
        ConnectionState state, X509Certificate2? certificate, out Dictionary<string, string> captures)
    {
        captures = new(StringComparer.OrdinalIgnoreCase);
        foreach (var condition in rule.Conditions)
        {
            var name = condition.Definition.Variable;
            var match = condition.Pattern.Match(Read(name, context, original, state, certificate));
            if (match.Success == condition.Definition.Negate) return false;
            if (match.Success)
                for (var index = 0; index < match.Groups.Count; index++)
                    captures[$"{name}_{index}"] = match.Groups[index].Value;
        }
        return true;
    }

    private static string? Expand(string? template, HttpContext context, OriginalRequest original,
        ConnectionState state, X509Certificate2? certificate, Dictionary<string, string> captures) =>
        template is null ? null : Template.Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            if (captures.TryGetValue(name, out var capture)) return capture;
            if (!IsVariable(name)) throw new InvalidOperationException("Unsupported or unmatched rewrite variable.");
            return Read(name, context, original, state, certificate);
        });

    private static void SetHeader(IHeaderDictionary headers, string name, string? value)
    {
        if (value is null) headers.Remove(name);
        else
        {
            if (value.Any(c => char.IsControl(c) && c != '\t'))
                throw new InvalidOperationException("Invalid rewritten header value.");
            headers[name] = value;
        }
    }

    private static bool IsVariable(string name) =>
        Variables.Contains(name) ||
        (name.StartsWith("http_req_", StringComparison.OrdinalIgnoreCase) && SyntheticKey.IsHeaderName(name[9..])) ||
        (name.StartsWith("http_resp_", StringComparison.OrdinalIgnoreCase) && SyntheticKey.IsHeaderName(name[10..]));

    private static string Read(string name, HttpContext context, OriginalRequest original,
        ConnectionState state, X509Certificate2? certificate)
    {
        if (name.StartsWith("http_req_", StringComparison.OrdinalIgnoreCase))
            return context.Request.Headers[name[9..]].ToString();
        if (name.StartsWith("http_resp_", StringComparison.OrdinalIgnoreCase))
            return context.Response.Headers[name[10..]].ToString();
        return name.ToLowerInvariant() switch
        {
            "var_client_certificate" => certificate?.ExportCertificatePem().Replace("\r", "").Replace("\n", "") ?? "",
            "var_client_certificate_subject" => certificate?.Subject ?? "",
            "var_client_certificate_issuer" => certificate?.Issuer ?? "",
            "var_client_certificate_serial" => certificate?.SerialNumber ?? "",
            "var_client_certificate_fingerprint" => certificate?.GetCertHashString(HashAlgorithmName.SHA1) ?? "",
            "var_client_certificate_start_date" => certificate?.NotBefore.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? "",
            "var_client_certificate_end_date" => certificate?.NotAfter.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? "",
            "var_client_certificate_verification" => state.Authentication == ClientAuthentication.Passthrough ?
                (certificate is null ? "NONE" : "PASSTHROUGH") : state.Verified ? "SUCCESS" : "NONE",
            "var_uri_path" => original.Path,
            "var_query_string" => original.Query.TrimStart('?'),
            "var_request_uri" => original.Url,
            "var_host" => original.Host,
            "var_request_method" => context.Request.Method,
            "var_client_ip" => context.Connection.RemoteIpAddress?.ToString() ?? "",
            "var_ssl_enabled" => context.Request.IsHttps ? "On" : "",
            _ => throw new InvalidOperationException("Unsupported rewrite variable.")
        };
    }

    private static readonly Regex Template = new(@"\{([A-Za-z0-9_!#$%&'*+.^`|~-]+)\}",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly HashSet<string> RestrictedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "X-Original-Host", "Connection", "Content-Length", "Transfer-Encoding", "Upgrade", "TE", "Trailer", "Keep-Alive",
        "Proxy-Authenticate", "Proxy-Authorization"
    };

    private static readonly HashSet<string> Variables = new(StringComparer.OrdinalIgnoreCase)
    {
        "var_client_certificate", "var_client_certificate_subject", "var_client_certificate_issuer",
        "var_client_certificate_serial", "var_client_certificate_fingerprint", "var_client_certificate_start_date",
        "var_client_certificate_end_date", "var_client_certificate_verification", "var_uri_path", "var_query_string",
        "var_request_uri", "var_host", "var_request_method", "var_client_ip", "var_ssl_enabled"
    };

    private sealed record CompiledRule(RewriteRule Rule, CompiledCondition[] Conditions);
    private sealed record CompiledCondition(RewriteCondition Definition, Regex Pattern);
}

internal sealed class RewriteDefinition
{
    public RewriteRule[] Rules { get; set; } = [];
}

internal sealed class RewriteRule
{
    public int Sequence { get; set; }
    public RewriteCondition[] Conditions { get; set; } = [];
    public Dictionary<string, string?> RequestHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string?> ResponseHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Path { get; set; }
    public string? Query { get; set; }
    public bool ReevaluatePathMap { get; set; }
}

internal sealed class RewriteCondition
{
    public string Variable { get; set; } = "";
    public string Pattern { get; set; } = "";
    public bool IgnoreCase { get; set; }
    public bool Negate { get; set; }
}
