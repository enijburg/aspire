using Microsoft.Extensions.Primitives;

namespace Aspire.ApiManagementSimulator;

internal enum PolicyFlow { Continue, ReturnResponse, Reject }

internal readonly record struct PolicyOutcome(PolicyFlow Flow, int Status = 0, PolicyError? Error = null,
    string? Body = null, IReadOnlyDictionary<string, StringValues>? Headers = null)
{
    internal static PolicyOutcome Continue => new(PolicyFlow.Continue);
    internal static PolicyOutcome Respond => new(PolicyFlow.ReturnResponse);

    internal static PolicyOutcome Reject(PolicyContext context, int status, string source, string reason,
        string message, string? body = null, IReadOnlyDictionary<string, StringValues>? headers = null) =>
        new(PolicyFlow.Reject, status, new PolicyError(source, reason, message, context.Section, context.Location.Scope, context.Location.Path, context.Location.Id), body, headers);
}
