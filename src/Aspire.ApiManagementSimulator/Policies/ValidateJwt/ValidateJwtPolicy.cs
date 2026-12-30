using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Xml.Linq;
using Microsoft.IdentityModel.Tokens;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

// Validates signed development JWTs using the existing IdentityModel stack.
internal sealed class ValidateJwtPolicy
{
    private static readonly object ValidatedTokens = new();
    private readonly TokenValidationParameters _parameters;
    private readonly ClaimRequirement[] _claims;
    private readonly string _header, _scheme, _message;
    private readonly int _status;

    private ValidateJwtPolicy(TokenValidationParameters parameters, ClaimRequirement[] claims,
        string header, string scheme, int status, string message, string? variable)
    {
        _parameters = parameters;
        _claims = claims;
        _header = header;
        _scheme = scheme;
        _status = status;
        _message = message;
        VariableName = variable;
    }

    internal string? VariableName { get; }

    internal static ValidateJwtPolicy Parse(XElement element, string? signingKeyFile = null)
    {
        Attributes(element, "header-name", "require-scheme", "require-expiration-time",
            "require-signed-tokens", "failed-validation-httpcode", "failed-validation-error-message",
            "clock-skew", "output-token-variable-name");

        if (!Boolean(element, "require-expiration-time", true) ||
            !Boolean(element, "require-signed-tokens", true))
        {
            throw new InvalidOperationException("Signed, expiring JWTs are required.");
        }

        var header = Literal((string?)element.Attribute("header-name") ?? "Authorization");
        if (!Aspire.GatewaySimulators.SyntheticKey.IsHeaderName(header))
        {
            throw new InvalidOperationException("Invalid JWT header name.");
        }
        var authorization = header.Equals("Authorization", StringComparison.OrdinalIgnoreCase);
        var scheme = Literal((string?)element.Attribute("require-scheme") ?? (authorization ? "Bearer" : ""));
        if ((authorization && !scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) ||
            (!authorization && scheme.Length != 0))
        {
            throw new InvalidOperationException("Only Bearer authorization or a raw JWT in a custom header is supported.");
        }
        var variable = (string?)element.Attribute("output-token-variable-name");
        if (variable is not null && !IsVariableName(variable))
        {
            throw new InvalidOperationException("Invalid output token variable name.");
        }
        var skew = (string?)element.Attribute("clock-skew") ?? "0";
        if (!int.TryParse(skew, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds is < 0 or > 300)
        {
            throw new InvalidOperationException("JWT clock skew must be 0–300 seconds.");
        }

        var sections = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var child in element.Elements())
        {
            if (child.Name.Namespace != XNamespace.None || child.HasAttributes ||
                HasNonWhitespaceText(child) ||
                child.Name.LocalName is not ("issuer-signing-keys" or "audiences" or "issuers" or "required-claims") ||
                !sections.TryAdd(child.Name.LocalName, child))
            {
                throw new InvalidOperationException("Unsupported or duplicate JWT policy section.");
            }
        }

        var keys = new List<SecurityKey>();
        var algorithms = new HashSet<string>(StringComparer.Ordinal);
        if (!sections.TryGetValue("issuer-signing-keys", out var signingKeys))
        {
            throw new InvalidOperationException("Explicit issuer signing keys are required.");
        }
        foreach (var key in signingKeys.Elements())
        {
            if (key.Name != "key" || key.HasElements)
            {
                throw new InvalidOperationException("Expected JWT signing key elements.");
            }
            Attributes(key, "id", "n", "e");
            SecurityKey securityKey;
            try
            {
                if (key.Attribute("n") is not null || key.Attribute("e") is not null)
                {
                    if (!string.IsNullOrWhiteSpace(key.Value))
                    {
                        throw new InvalidOperationException("RSA keys must contain only public n/e attributes.");
                    }
                    var modulus = Base64UrlEncoder.DecodeBytes(Required(key, "n"));
                    var exponent = Base64UrlEncoder.DecodeBytes(Required(key, "e"));
                    if (modulus.Length < 256 || exponent.Length == 0)
                    {
                        throw new InvalidOperationException("RSA signing keys must be at least 2048 bits.");
                    }
                    var rsaParameters = new System.Security.Cryptography.RSAParameters
                    {
                        Modulus = modulus,
                        Exponent = exponent
                    };
                    using var rsa = System.Security.Cryptography.RSA.Create();
                    rsa.ImportParameters(rsaParameters);
                    if (rsa.KeySize < 2048)
                    {
                        throw new InvalidOperationException("RSA signing keys must be at least 2048 bits.");
                    }
                    securityKey = new RsaSecurityKey(rsaParameters);
                    algorithms.Add(SecurityAlgorithms.RsaSha256);
                }
                else
                {
                    var keyValue = key.Value.Trim();
                    if (keyValue == "{{dev-jwt-signing-key}}")
                    {
                        if (string.IsNullOrWhiteSpace(signingKeyFile) || !File.Exists(signingKeyFile) ||
                            new FileInfo(signingKeyFile).Length > 8192)
                        {
                            throw new InvalidOperationException("A mounted signing key file is required for the dev-jwt-signing-key named value.");
                        }
                        keyValue = File.ReadAllText(signingKeyFile).Trim();
                    }
                    var bytes = Convert.FromBase64String(keyValue);
                    if (bytes.Length < 32)
                    {
                        throw new InvalidOperationException("HS256 keys must contain at least 256 bits.");
                    }
                    securityKey = new SymmetricSecurityKey(bytes);
                    algorithms.Add(SecurityAlgorithms.HmacSha256);
                }
            }
            catch (Exception exception) when (exception is FormatException or System.Security.Cryptography.CryptographicException or ArgumentException)
            {
                throw new InvalidOperationException("Invalid JWT signing key encoding.");
            }
            if (key.Attribute("id") is { } id)
            {
                securityKey.KeyId = Literal(id.Value);
            }
            keys.Add(securityKey);
        }
        if (keys.Count == 0)
        {
            throw new InvalidOperationException("At least one issuer signing key is required.");
        }

        var claims = new List<ClaimRequirement>();
        if (sections.TryGetValue("required-claims", out var requirements))
        {
            foreach (var claim in requirements.Elements())
            {
                if (claim.Name != "claim" || HasNonWhitespaceText(claim))
                {
                    throw new InvalidOperationException("Expected required JWT claim elements.");
                }
                Attributes(claim, "name", "match", "separator");
                var name = Required(claim, "name");
                var match = (string?)claim.Attribute("match") ?? "all";
                var separator = (string?)claim.Attribute("separator");
                if (separator is not null)
                {
                    Literal(separator);
                }
                var values = Values(claim);
                if (name.Length == 0 || match is not ("all" or "any") || separator is "")
                {
                    throw new InvalidOperationException("Invalid required JWT claim.");
                }
                claims.Add(new ClaimRequirement(name, values, match == "all", separator));
            }
        }

        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = ReadValues(sections, "issuers", "issuer"),
            ValidateAudience = true,
            ValidAudiences = ReadValues(sections, "audiences", "audience"),
            IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = keys,
            ValidAlgorithms = algorithms,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(seconds)
        };
        return new ValidateJwtPolicy(parameters, claims.ToArray(), header, scheme,
            Status(element, "failed-validation-httpcode", 401),
            Literal((string?)element.Attribute("failed-validation-error-message") ?? "Unauthorized"), variable);
    }

    internal Task<PolicyOutcome> ApplyAsync(HttpContext context)
    {
        // Do not accept duplicate token headers or read unvalidated claims.
        var values = context.Request.Headers[_header];
        var reason = values.Count == 0 ? "TokenNotPresent" : "JwtInvalid";
        if (values.Count == 1 && values[0] is { } raw)
        {
            var token = raw;
            if (_scheme.Length != 0)
            {
                var prefix = _scheme + " ";
                token = raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    ? raw[prefix.Length..] : "";
            }

            var handler = new JwtSecurityTokenHandler
            {
                MapInboundClaims = false,
                MaximumTokenSizeInBytes = 16 * 1024
            };
            if (token.Length != 0 && handler.CanReadToken(token))
            {
                try
                {
                    var principal = handler.ValidateToken(token, _parameters, out _);
                    if (_claims.All(requirement => requirement.Matches(principal)))
                    {
                        if (VariableName is { } variable)
                        {
                            if (!context.Items.TryGetValue(ValidatedTokens, out var stored))
                            {
                                stored = new Dictionary<string, ClaimsPrincipal>(StringComparer.Ordinal);
                                context.Items[ValidatedTokens] = stored;
                            }
                            ((Dictionary<string, ClaimsPrincipal>)stored!)[variable] = principal;
                            PolicyContext.Get(context).Variables[variable] = new ValidatedPolicyJwt(principal);
                        }
                        return Task.FromResult(PolicyOutcome.Continue);
                    }
                }
                catch (SecurityTokenException exception)
                {
                    reason = exception switch
                    {
                        SecurityTokenExpiredException => "TokenExpired",
                        SecurityTokenInvalidAudienceException => "TokenAudienceNotAllowed",
                        SecurityTokenInvalidIssuerException => "TokenIssuerNotAllowed",
                        SecurityTokenInvalidSignatureException => "TokenSignatureInvalid",
                        _ => "JwtInvalid"
                    };
                }
                catch (ArgumentException)
                {
                    // Malformed tokens fail closed.
                }
            }
        }
        var headers = _status == StatusCodes.Status401Unauthorized
            ? new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { ["WWW-Authenticate"] = "Bearer" }
            : null;
        return Task.FromResult(PolicyOutcome.Reject(PolicyContext.Get(context), _status, "validate-jwt", reason,
            "JWT validation failed.", _message, headers));
    }

    internal static string? ReadValidatedClaim(HttpContext context, string variable, string claim)
    {
        if (context.Items.TryGetValue(ValidatedTokens, out var stored) &&
            stored is Dictionary<string, ClaimsPrincipal> tokens &&
            tokens.TryGetValue(variable, out var principal))
        {
            var values = principal.FindAll(claim).Select(item => item.Value).ToArray();
            return values.Length == 1 && !string.IsNullOrWhiteSpace(values[0]) ? values[0] : null;
        }
        return null;
    }

    internal static bool IsVariableName(string name) =>
        name.Length is > 0 and <= 128 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private static string[] ReadValues(Dictionary<string, XElement> sections, string section, string item)
    {
        if (!sections.TryGetValue(section, out var element) ||
            element.Elements().Any(child => child.Name != item || child.HasAttributes || child.HasElements))
        {
            throw new InvalidOperationException("Expected explicit JWT " + section + ".");
        }
        var values = element.Elements().Select(child => Literal(child.Value)).ToArray();
        if (values.Length == 0 || values.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("At least one JWT " + item + " is required.");
        }
        return values;
    }

    private sealed record ClaimRequirement(string Name, string[] Values, bool All, string? Separator)
    {
        internal bool Matches(ClaimsPrincipal principal)
        {
            var supplied = principal.FindAll(Name).Select(claim => claim.Value)
                .SelectMany(value => Separator is null ? new[] { value } : value.Split(Separator, StringSplitOptions.None))
                .ToHashSet(StringComparer.Ordinal);
            return supplied.Count > 0 && (Values.Length == 0 ||
                (All ? Values.All(supplied.Contains) : Values.Any(supplied.Contains)));
        }
    }
}
