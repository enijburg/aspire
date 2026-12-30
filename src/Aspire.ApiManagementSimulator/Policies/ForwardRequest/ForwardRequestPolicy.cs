using System.Globalization;
using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

internal sealed record ForwardRequestOptions(TimeSpan Timeout, bool FailOnErrorStatus, bool? BufferResponse);

internal static class ForwardRequestPolicy
{
    internal static Func<HttpContext, Task<PolicyOutcome>> Compile(XElement element, int defaultTimeout)
    {
        Attributes(element, "timeout", "timeout-ms", "fail-on-error-status-code", "buffer-response");
        Empty(element);
        var seconds = element.Attribute("timeout");
        var milliseconds = element.Attribute("timeout-ms");
        if (seconds is not null && milliseconds is not null)
            throw new InvalidOperationException("Specify only one forward timeout.");
        var timeout = TimeSpan.FromSeconds(defaultTimeout);
        if ((milliseconds ?? seconds) is { } value)
        {
            if (!int.TryParse(value.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                number < 1 || number > (milliseconds is null ? 600 : 600_000))
                throw new InvalidOperationException("Invalid forwarding timeout.");
            timeout = milliseconds is null ? TimeSpan.FromSeconds(number) : TimeSpan.FromMilliseconds(number);
        }
        var options = new ForwardRequestOptions(timeout, Boolean(element, "fail-on-error-status-code", false),
            element.Attribute("buffer-response") is null ? null : Boolean(element, "buffer-response", true));
        return http =>
        {
            var context = PolicyContext.Get(http);
            context.ForwardOptions = options;
            context.ForwardLocation = context.Location;
            return Task.FromResult(PolicyOutcome.Continue);
        };
    }
}
