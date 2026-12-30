using Aspire.GatewaySimulators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Aspire.ApiManagementSimulator;

// Recognize the narrow authenticated-source mapping by syntax, not source formatting.
internal static class TrustedHeaderExpression
{
    internal static Func<HttpContext, string?>? Compile(string expression, string? protectedHeader)
    {
        if (!expression.StartsWith("@(", StringComparison.Ordinal)) return null;
        var syntax = SyntaxFactory.ParseExpression(expression[1..]);
        if (syntax.ContainsDiagnostics ||
            Unwrap(syntax) is not InvocationExpressionSyntax invocation ||
            invocation.Expression is not MemberAccessExpressionSyntax method ||
            method.Name is not IdentifierNameSyntax methodName || methodName.Identifier.ValueText != "GetValueOrDefault" ||
            method.Expression is not MemberAccessExpressionSyntax headers || headers.Name.Identifier.ValueText != "Headers" ||
            headers.Expression is not MemberAccessExpressionSyntax request || request.Name.Identifier.ValueText != "Request" ||
            request.Expression is not IdentifierNameSyntax context || context.Identifier.ValueText != "context" ||
            invocation.ArgumentList.Arguments.Count != 2)
            return null;

        var arguments = invocation.ArgumentList.Arguments;
        if (arguments.Any(arg => arg.NameColon is not null || !arg.RefKindKeyword.IsKind(SyntaxKind.None)) ||
            arguments[0].Expression is not LiteralExpressionSyntax nameLiteral ||
            !nameLiteral.IsKind(SyntaxKind.StringLiteralExpression) ||
            arguments[1].Expression is not LiteralExpressionSyntax defaultLiteral ||
            !defaultLiteral.IsKind(SyntaxKind.StringLiteralExpression) || defaultLiteral.Token.ValueText.Length != 0)
            return null;

        var name = nameLiteral.Token.ValueText;
        if (!string.Equals(name, protectedHeader, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only the authenticated synthetic key header may be mapped directly.");

        return http =>
        {
            var values = http.Request.Headers[name];
            return values.Count == 1 && SyntheticKey.IsValid(values[0]) ? values[0] : null;
        };
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax syntax)
    {
        while (syntax is ParenthesizedExpressionSyntax parent) syntax = parent.Expression;
        return syntax;
    }
}
