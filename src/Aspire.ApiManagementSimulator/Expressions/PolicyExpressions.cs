using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Aspire.ApiManagementSimulator;

// Roslyn is only a parser. No compilation, scripting, reflection, arbitrary
// constructors or arbitrary CLR method invocation are ever used.
internal sealed class PolicyExpressions(PolicySettings settings)
{
    private HashSet<string> _localNames = new(StringComparer.Ordinal);
    private bool _requiresRequestBody;
    private bool _requiresResponseBody;
    internal bool TakeResponseBodyRequirement()
    {
        var result = _requiresResponseBody;
        _requiresResponseBody = false;
        return result;
    }
    internal bool TakeRequestBodyRequirement()
    {
        var result = _requiresRequestBody;
        _requiresRequestBody = false;
        return result;
    }

    private static HashSet<string> MemberNames(SyntaxNode syntax) => syntax.DescendantNodesAndSelf()
        .Select(node => node switch
        {
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
            _ => null
        }).OfType<string>().ToHashSet(StringComparer.Ordinal);

    internal Func<PolicyContext, object?> Compile(string source, bool forbidRequestHeaderReads = false)
    {
        if (source.Length > 16 * 1024) throw Unsupported();
        var trimmed = source.Trim();
        if (!trimmed.StartsWith("@(", StringComparison.Ordinal) && !trimmed.StartsWith("@{", StringComparison.Ordinal))
        {
            var constant = settings.Literal(source);
            return _ => constant;
        }
        var masked = settings.Mask(trimmed[1..]);
        SyntaxNode syntax = trimmed.StartsWith("@{", StringComparison.Ordinal)
            ? SyntaxFactory.ParseStatement(masked) : SyntaxFactory.ParseExpression(masked);
        if (syntax.ContainsDiagnostics || syntax.DescendantNodesAndSelf().Take(1025).Count() > 1024 ||
            syntax.DescendantNodes().Any(node => node.Ancestors().Take(65).Count() > 64))
            throw Unsupported();
        var members = MemberNames(syntax);
        if (members.Contains("Request") && members.Contains("Body")) _requiresRequestBody = true;
        if (members.Contains("Response") && members.Contains("Body")) _requiresResponseBody = true;
        if (forbidRequestHeaderReads && members.Contains("Request") && members.Contains("Headers"))
            throw new InvalidOperationException("Direct request header reads require trusted identity mapping.");
        _localNames = syntax.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .Select(variable => variable.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        if (syntax is ExpressionSyntax expression)
        {
            var evaluate = Build(expression);
            return context => evaluate(new Frame(context));
        }
        if (syntax is BlockSyntax block)
        {
            var evaluate = Statement(block);
            return context =>
            {
                var result = evaluate(new Frame(context));
                return result.Returned ? result.Value : throw new InvalidOperationException("Policy block did not return a value.");
            };
        }
        throw Unsupported();
    }

    internal Func<PolicyContext, string> Text(string source, bool forbidRequestHeaderReads = false)
    {
        var evaluate = Compile(source, forbidRequestHeaderReads);
        return context => AsString(evaluate(context));
    }

    internal static string AsString(object? value) => value switch
    {
        null => "",
        string text => text,
        JsonValue json => json.ToString(),
        JsonNode node => node.ToJsonString(),
        bool b => b ? "True" : "False",
        int or long or double or decimal or Guid or DateTime or TimeSpan =>
            Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
        PolicyUrl url => url.Text,
        _ => throw new InvalidOperationException("Expected a policy string value.")
    };

    internal static bool AsBool(object? value) => value is bool flag ? flag :
        throw new InvalidOperationException("Expected a Boolean policy value.");

    private Func<Frame, object?> Build(ExpressionSyntax node)
    {
        switch (node)
        {
            case ParenthesizedExpressionSyntax parent:
                return Build(parent.Expression);
            case LiteralExpressionSyntax literal:
            {
                var value = literal.Token.Value;
                if (literal.IsKind(SyntaxKind.NullLiteralExpression)) return _ => null;
                if (literal.IsKind(SyntaxKind.TrueLiteralExpression)) return _ => true;
                if (literal.IsKind(SyntaxKind.FalseLiteralExpression)) return _ => false;
                if (value is string text) { var expanded = settings.Expand(text); return _ => expanded; }
                if (value is bool or int or long or double or decimal) return _ => value;
                throw Unsupported();
            }
            case IdentifierNameSyntax identifier:
            {
                var name = identifier.Identifier.ValueText;
                if (name is not ("context" or "String" or "DateTime" or "StringComparison" or "Newtonsoft") && !_localNames.Contains(name))
                    throw Unsupported();
                return frame => name switch
                {
                    "context" => frame.Context,
                    "String" => StaticType.String,
                    "DateTime" => StaticType.DateTime,
                    "StringComparison" => StaticType.Comparison,
                    "Newtonsoft" => StaticType.Newtonsoft,
                    _ => frame.Locals.TryGetValue(name, out var value) ? value :
                        throw new InvalidOperationException("Unknown policy local variable.")
                };
            }
            case PredefinedTypeSyntax predefined when predefined.Keyword.IsKind(SyntaxKind.StringKeyword):
                return _ => StaticType.String;
            case MemberAccessExpressionSyntax member:
            {
                var receiver = Build(member.Expression);
                var name = member.Name.Identifier.ValueText;
                ValidateMember(name);
                return frame => ReadMember(receiver(frame), name, frame);
            }
            case MemberBindingExpressionSyntax member:
            {
                var name = member.Name.Identifier.ValueText;
                ValidateMember(name);
                return frame => ReadMember(frame.Bound, name, frame);
            }
            case ElementAccessExpressionSyntax element:
            {
                var target = Build(element.Expression);
                var index = SingleArgument(element.ArgumentList.Arguments);
                return frame => Index(target(frame), AsString(index(frame)));
            }
            case ElementBindingExpressionSyntax element:
            {
                var index = SingleArgument(element.ArgumentList.Arguments);
                return frame => Index(frame.Bound, AsString(index(frame)));
            }
            case ConditionalAccessExpressionSyntax conditional:
            {
                var target = Build(conditional.Expression);
                var child = Build(conditional.WhenNotNull);
                return frame =>
                {
                    var value = target(frame);
                    if (value is null) return null;
                    var previous = frame.Bound;
                    try { frame.Bound = value; return child(frame); }
                    finally { frame.Bound = previous; }
                };
            }
            case InvocationExpressionSyntax invocation:
                return Call(invocation);
            case CastExpressionSyntax cast:
            {
                var type = cast.Type.ToString();
                if (type is not ("string" or "bool" or "int" or "long" or "IResponse" or "JObject" or "Jwt"))
                    throw Unsupported();
                var operand = Build(cast.Expression);
                return frame => Cast(operand(frame), type);
            }
            case PrefixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.LogicalNotExpression):
            {
                var operand = Build(unary.Operand);
                return frame => !AsBool(operand(frame));
            }
            case BinaryExpressionSyntax binary:
                return Binary(binary);
            case ConditionalExpressionSyntax conditional:
            {
                var check = Build(conditional.Condition);
                var yes = Build(conditional.WhenTrue);
                var no = Build(conditional.WhenFalse);
                return frame => AsBool(check(frame)) ? yes(frame) : no(frame);
            }
            case InterpolatedStringExpressionSyntax interpolation:
                return Interpolate(interpolation);
            case ObjectCreationExpressionSyntax creation:
                return Construct(creation);
            default:
                throw Unsupported();
        }
    }

    private Func<Frame, object?> SingleArgument(SeparatedSyntaxList<ArgumentSyntax> arguments)
    {
        if (arguments.Count != 1 || arguments[0].NameColon is not null ||
            !arguments[0].RefKindKeyword.IsKind(SyntaxKind.None)) throw Unsupported();
        return Build(arguments[0].Expression);
    }

    private Func<Frame, object?> Binary(BinaryExpressionSyntax binary)
    {
        var left = Build(binary.Left);
        var right = Build(binary.Right);
        return binary.Kind() switch
        {
            SyntaxKind.CoalesceExpression => frame => left(frame) ?? right(frame),
            SyntaxKind.LogicalAndExpression => frame => AsBool(left(frame)) && AsBool(right(frame)),
            SyntaxKind.LogicalOrExpression => frame => AsBool(left(frame)) || AsBool(right(frame)),
            SyntaxKind.EqualsExpression => frame => Equals(left(frame), right(frame)),
            SyntaxKind.NotEqualsExpression => frame => !Equals(left(frame), right(frame)),
            // Concatenation is string-only; arbitrary arithmetic is intentionally unsupported.
            SyntaxKind.AddExpression when binary.Left is LiteralExpressionSyntax l && l.Token.Value is string ||
                                          binary.Right is LiteralExpressionSyntax r && r.Token.Value is string =>
                frame => Bounded(AsString(left(frame)) + AsString(right(frame))),
            SyntaxKind.LessThanExpression => frame => Number(left(frame)) < Number(right(frame)),
            SyntaxKind.GreaterThanExpression => frame => Number(left(frame)) > Number(right(frame)),
            SyntaxKind.LessThanOrEqualExpression => frame => Number(left(frame)) <= Number(right(frame)),
            SyntaxKind.GreaterThanOrEqualExpression => frame => Number(left(frame)) >= Number(right(frame)),
            _ => throw Unsupported()
        };
    }

    private static double Number(object? value) => value is int or long or double or decimal
        ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : throw Unsupported();

    private Func<Frame, object?> Interpolate(InterpolatedStringExpressionSyntax node)
    {
        var parts = node.Contents.Select(content =>
        {
            if (content is InterpolatedStringTextSyntax text)
            {
                var value = settings.Expand(text.TextToken.ValueText);
                return (Func<Frame, string>)(_ => value);
            }
            if (content is not InterpolationSyntax interpolation || interpolation.AlignmentClause is not null)
                throw Unsupported();
            var valueExpression = Build(interpolation.Expression);
            var format = interpolation.FormatClause?.FormatStringToken.ValueText;
            if (format is { Length: > 32 }) throw Unsupported();
            return frame => Format(valueExpression(frame), format);
        }).ToArray();
        return frame =>
        {
            var result = new StringBuilder();
            foreach (var part in parts)
            {
                result.Append(part(frame));
                if (result.Length > PolicySettings.MaxBodyBytes) throw Unsupported();
            }
            return result.ToString();
        };
    }

    private static string Format(object? value, string? format) => format is null ? AsString(value) :
        value switch
        {
            DateTime date => date.ToString(format, CultureInfo.InvariantCulture),
            Guid guid => guid.ToString(format),
            int number => number.ToString(format, CultureInfo.InvariantCulture),
            long number => number.ToString(format, CultureInfo.InvariantCulture),
            _ => throw Unsupported()
        };

    private Func<Frame, object?> Construct(ObjectCreationExpressionSyntax creation)
    {
        if (creation.Initializer is not null || creation.ArgumentList is null) throw Unsupported();
        var args = creation.ArgumentList.Arguments.Select(argument =>
        {
            if (argument.NameColon is not null || !argument.RefKindKeyword.IsKind(SyntaxKind.None)) throw Unsupported();
            return Build(argument.Expression);
        }).ToArray();
        return creation.Type.ToString() switch
        {
            "JProperty" when args.Length == 2 => frame => new JsonProperty(AsString(args[0](frame)), ToJson(args[1](frame))),
            "JObject" when args.Length <= 64 => frame =>
            {
                var result = new JsonObject();
                foreach (var argument in args)
                {
                    if (argument(frame) is not JsonProperty property) throw Unsupported();
                    result.Add(property.Name, property.Value);
                }
                return result;
            },
            _ => throw Unsupported()
        };
    }

    private static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        int number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        decimal number => JsonValue.Create(number),
        Guid guid => JsonValue.Create(guid),
        DateTime date => JsonValue.Create(date),
        _ => throw Unsupported()
    };

    private Func<Frame, object?> Call(InvocationExpressionSyntax invocation)
    {
        Func<Frame, object?> receiver;
        SimpleNameSyntax method;
        switch (invocation.Expression)
        {
            case MemberAccessExpressionSyntax access:
                receiver = Build(access.Expression); method = access.Name; break;
            case MemberBindingExpressionSyntax binding:
                receiver = frame => frame.Bound; method = binding.Name; break;
            default: throw Unsupported();
        }
        var name = method.Identifier.ValueText;
        var type = method is GenericNameSyntax generic && generic.TypeArgumentList.Arguments.Count == 1
            ? generic.TypeArgumentList.Arguments[0].ToString() : null;
        if (method is GenericNameSyntax && type is null) throw Unsupported();
        var arguments = invocation.ArgumentList.Arguments;
        if (name is not ("GetValueOrDefault" or "ContainsKey" or "As" or "ToString" or "IsNullOrEmpty" or
            "IsNullOrWhiteSpace" or "Equals" or "ToUpper" or "ToUpperInvariant" or "Trim" or "StartsWith"))
            throw Unsupported();
        if (type is not null && type is not ("string" or "bool" or "int" or "JObject")) throw Unsupported();
        if (arguments.Count > 3 || arguments.Any(arg => !arg.RefKindKeyword.IsKind(SyntaxKind.None) ||
                arg.NameColon is not null && (name != "As" || arg.NameColon.Name.Identifier.ValueText != "preserveContent")))
            throw Unsupported();
        // Non-preserving reads are not simulated. Require explicit true so a policy
        // cannot accidentally consume the forwarding body.
        if (name == "As" && (arguments.Count != 1 || !arguments[0].Expression.IsKind(SyntaxKind.TrueLiteralExpression)
            || type is not ("string" or "JObject"))) throw Unsupported();
        var evaluate = arguments.Select(arg => Build(arg.Expression)).ToArray();
        return frame => Invoke(receiver(frame), name, type, evaluate.Select(arg => arg(frame)).ToArray());
    }

    private static object? Invoke(object? receiver, string name, string? type, object?[] args)
    {
        return (receiver, name, args.Length) switch
        {
            (PolicyBody body, "As", 1) when type == "string" => body.Text(),
            (PolicyBody body, "As", 1) when type == "JObject" => body.Json(),
            (Dictionary<string, object?> variables, "GetValueOrDefault", 2) =>
                variables.TryGetValue(AsString(args[0]), out var value) ? Cast(value, type) : args[1],
            (Dictionary<string, object?> variables, "ContainsKey", 1) => variables.ContainsKey(AsString(args[0])),
            (ValidatedPolicyJwt jwt, "GetValueOrDefault", 2) => Claim(jwt, AsString(args[0])) ?? args[1],
            (IHeaderDictionary headers, "GetValueOrDefault", 2) =>
                headers.TryGetValue(AsString(args[0]), out var value) && value.Count == 1 ? value[0] : args[1],
            (IQueryCollection query, "GetValueOrDefault", 2) =>
                query.TryGetValue(AsString(args[0]), out var value) && value.Count == 1 ? value[0] : args[1],
            (StaticType.String, "IsNullOrEmpty", 1) => string.IsNullOrEmpty(args[0] as string),
            (StaticType.String, "IsNullOrWhiteSpace", 1) => string.IsNullOrWhiteSpace(args[0] as string),
            (StaticType.String, "Equals", 2) => string.Equals(args[0] as string, args[1] as string, StringComparison.Ordinal),
            (StaticType.String, "Equals", 3) when args[2] is StringComparison cmp => string.Equals(args[0] as string, args[1] as string, cmp),
            (string text, "Equals", 1) => string.Equals(text, args[0] as string, StringComparison.Ordinal),
            (string text, "Equals", 2) when args[1] is StringComparison cmp => string.Equals(text, args[0] as string, cmp),
            (string text, "StartsWith", 1) => text.StartsWith(AsString(args[0]), StringComparison.Ordinal),
            (string text, "StartsWith", 2) when args[1] is StringComparison cmp => text.StartsWith(AsString(args[0]), cmp),
            (string text, "ToUpper" or "ToUpperInvariant", 0) => text.ToUpperInvariant(),
            (string text, "Trim", 0) => text.Trim(),
            (JsonObject json, "ToString", 1) when args[0] is StaticType.Indented =>
                json.ToJsonString(new JsonSerializerOptions(JsonSerializerOptions.Default) { WriteIndented = true }),
            (_, "ToString", 0) => AsString(receiver),
            (_, "ToString", 1) when args[0] is string format && format.Length <= 32 => Format(receiver, format),
            _ => throw Unsupported()
        };
    }

    private static string? Claim(ValidatedPolicyJwt jwt, string name)
    {
        var values = jwt.Principal.FindAll(name).Select(claim => claim.Value).ToArray();
        return values.Length == 1 ? values[0] : null;
    }

    private static object? Cast(object? value, string? type) => type switch
    {
        null => value,
        "string" when value is null or string => value,
        "bool" when value is bool => value,
        "int" when value is int => value,
        "int" when value is double d && d >= int.MinValue && d <= int.MaxValue => (int)d,
        "long" when value is long or int => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        "IResponse" when value is null or PolicyHttpResponse => value,
        "JObject" when value is null or JsonObject => value,
        "Jwt" when value is ValidatedPolicyJwt => value,
        _ => throw Unsupported()
    };

    private static object? Index(object? receiver, string key) => receiver switch
    {
        Dictionary<string, object?> variables => variables.TryGetValue(key, out var value) ? value : null,
        JsonObject json => json[key],
        RouteValueDictionary route => route.TryGetValue(key, out var value) ? value?.ToString() : null,
        IQueryCollection query => query.TryGetValue(key, out var value) && value.Count == 1 ? value[0] : null,
        _ => throw Unsupported()
    };

    private void ValidateMember(string name)
    {
        if (name is not ("Request" or "Response" or "Variables" or "Product" or "Api" or "Operation" or "Subscription" or
            "RequestId" or "Timestamp" or "Elapsed" or "LastError" or "Headers" or "Body" or "Method" or "OriginalUrl" or
            "Url" or "IpAddress" or "MatchedParameters" or "Path" or "Query" or "StatusCode" or "Id" or "TotalMilliseconds" or
            "UtcNow" or "Ordinal" or "OrdinalIgnoreCase" or "Json" or "Formatting" or "Indented" or
            "Source" or "Reason" or "Message" or "Section" or "Scope" or "PolicyId" or "Claims"))
            throw Unsupported();
    }

    private static object? ReadMember(object? receiver, string name, Frame frame) => (receiver, name) switch
    {
        (ValidatedPolicyJwt jwt, "Claims") => jwt,
        (PolicyContext context, "Request") => new RequestView(context),
        (PolicyContext context, "Response") => new ResponseView(context),
        (PolicyContext context, "Variables") => context.Variables,
        (PolicyContext context, "Product" or "Api" or "Operation" or "Subscription") =>
            context.Metadata(name) is { } id ? new Metadata(id) : null,
        (PolicyContext context, "RequestId") => context.RequestId,
        (PolicyContext context, "Timestamp") => context.Timestamp,
        (PolicyContext context, "Elapsed") => context.Elapsed,
        (PolicyContext context, "LastError") => context.LastError,
        (RequestView request, "Headers") => request.Context.Http.Request.Headers,
        (RequestView request, "Body") => request.Context.RequestBody,
        (RequestView request, "Method") => request.Context.Http.Request.Method,
        (RequestView request, "OriginalUrl") => new PolicyUrl(request.Context.OriginalUrl, request.Context.OriginalQuery, request.Context.OriginalPath),
        (RequestView request, "Url") => new PolicyUrl(request.Context.Http.Request.GetDisplayUrl(), request.Context.Http.Request.Query, request.Context.Http.Request.Path.Value ?? ""),
        (RequestView request, "IpAddress") => request.Context.Http.Connection.RemoteIpAddress?.ToString(),
        (RequestView request, "MatchedParameters") => request.Context.MatchedParameters,
        (ResponseView response, "Body") => response.Context.ResponseBody,
        (ResponseView response, "Headers") => response.Context.Http.Response.Headers,
        (ResponseView response, "StatusCode") => response.Context.Http.Response.StatusCode,
        (PolicyHttpResponse response, "Body") => response.Body,
        (PolicyHttpResponse response, "StatusCode") => response.StatusCode,
        (PolicyUrl url, "Query") => url.Query,
        (PolicyUrl url, "Path") => url.Path,
        (Metadata metadata, "Id") => metadata.Id,
        (TimeSpan time, "TotalMilliseconds") => time.TotalMilliseconds,
        (StaticType.DateTime, "UtcNow") => frame.Context.Clock.GetUtcNow().UtcDateTime,
        (StaticType.Comparison, "Ordinal") => StringComparison.Ordinal,
        (StaticType.Comparison, "OrdinalIgnoreCase") => StringComparison.OrdinalIgnoreCase,
        (StaticType.Newtonsoft, "Json") => StaticType.Json,
        (StaticType.Json, "Formatting") => StaticType.Formatting,
        (StaticType.Formatting, "Indented") => StaticType.Indented,
        (PolicyError error, "Source") => error.Source,
        (PolicyError error, "Reason") => error.Reason,
        (PolicyError error, "Message") => error.Message,
        (PolicyError error, "Section") => error.Section,
        (PolicyError error, "Scope") => error.Scope,
        (PolicyError error, "Path") => error.Path,
        (PolicyError error, "PolicyId") => error.PolicyId,
        _ => throw Unsupported()
    };

    private Func<Frame, StatementResult> Statement(StatementSyntax statement)
    {
        switch (statement)
        {
            case BlockSyntax block:
            {
                var steps = block.Statements.Select(Statement).ToArray();
                return frame =>
                {
                    foreach (var step in steps)
                    {
                        var result = step(frame);
                        if (result.Returned) return result;
                    }
                    return default;
                };
            }
            case ReturnStatementSyntax { Expression: { } expression }:
            {
                var value = Build(expression);
                return frame => new StatementResult(true, value(frame));
            }
            case LocalDeclarationStatementSyntax local when local.Declaration.Type.ToString() is "var" or "string" or "bool" or "int":
            {
                if (local.Modifiers.Count != 0 || !local.UsingKeyword.IsKind(SyntaxKind.None) ||
                    local.Declaration.Variables.Count != 1 ||
                    local.Declaration.Variables[0].Initializer is not { } initializer) throw Unsupported();
                var name = local.Declaration.Variables[0].Identifier.ValueText;
                EnsureLocalName(name);
                var value = Build(initializer.Value);
                return frame => { if (!frame.Locals.TryAdd(name, value(frame))) throw Unsupported(); return default; };
            }
            case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }
                when assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignment.Left is IdentifierNameSyntax identifier:
            {
                var name = identifier.Identifier.ValueText;
                EnsureLocalName(name);
                var value = Build(assignment.Right);
                return frame =>
                {
                    if (!frame.Locals.ContainsKey(name)) throw Unsupported();
                    frame.Locals[name] = value(frame);
                    return default;
                };
            }
            case IfStatementSyntax conditional:
            {
                var condition = Build(conditional.Condition);
                var yes = Statement(conditional.Statement);
                var no = conditional.Else is null ? (Func<Frame, StatementResult>)(_ => default) :
                    Statement(conditional.Else.Statement);
                return frame => AsBool(condition(frame)) ? yes(frame) : no(frame);
            }
            default:
                throw Unsupported();
        }
    }

    private static void EnsureLocalName(string name)
    {
        if (name is "context" or "String" or "DateTime" or "StringComparison" or "Newtonsoft") throw Unsupported();
    }

    private static string Bounded(string value) => value.Length <= PolicySettings.MaxBodyBytes ? value : throw Unsupported();
    private static InvalidOperationException Unsupported() => new("Unsupported or invalid policy expression.");
    private sealed class Frame(PolicyContext context)
    {
        internal PolicyContext Context { get; } = context;
        internal Dictionary<string, object?> Locals { get; } = new(StringComparer.Ordinal);
        internal object? Bound { get; set; }
    }
    private readonly record struct StatementResult(bool Returned, object? Value);
    private sealed record RequestView(PolicyContext Context);
    private sealed record ResponseView(PolicyContext Context);
    private sealed record Metadata(string Id);
    private sealed record PolicyUrl(string Text, IQueryCollection Query, string Path);
    private sealed record JsonProperty(string Name, JsonNode? Value);
    private enum StaticType { String, DateTime, Comparison, Newtonsoft, Json, Formatting, Indented }
}
