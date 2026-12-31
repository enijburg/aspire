using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.Diagnostics;

namespace Aspire.ApplicationGatewaySimulator.Features.Errors;

internal sealed class GatewayErrors
{
    private static readonly HashSet<int> CustomStatuses = [400, 403, 405, 408, 500, 502, 503, 504];
    private readonly Dictionary<int, byte[]> _global;
    private readonly Dictionary<string, Dictionary<int, byte[]>> _listeners = new(StringComparer.OrdinalIgnoreCase);

    internal GatewayErrors(GatewayConfiguration config)
    {
        _global = Load(config.ErrorPages);
        foreach (var (name, listener) in config.Listeners)
            if (listener.ErrorPages.Count > 0) _listeners.Add(name, Load(listener.ErrorPages));
    }

    private static Dictionary<int, byte[]> Load(Dictionary<int, string> files) =>
        files.ToDictionary(pair => pair.Key, pair =>
        {
            ConfigurationValidation.Require(CustomStatuses.Contains(pair.Key), "Unsupported custom error page status.");
            ConfigurationValidation.Require(Path.GetExtension(pair.Value).Equals(".html", StringComparison.OrdinalIgnoreCase) ||
                Path.GetExtension(pair.Value).Equals(".htm", StringComparison.OrdinalIgnoreCase), "Custom error pages must be HTML files.");
            using var stream = File.OpenRead(pair.Value);
            ConfigurationValidation.Require(stream.Length is > 0 and <= 1_048_576, "Custom error page exceeds 1 MiB or is empty.");
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            // Reject invalid UTF-8 rather than advertising misleading encoding.
            _ = new System.Text.UTF8Encoding(false, true).GetString(bytes);
            return bytes;
        });

    internal async Task WriteAsync(HttpContext context, GatewayAccessLog access, int status, string reason)
    {
        access.ErrorInfo = reason;
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }
        if (context.RequestAborted.IsCancellationRequested) return;
        context.Response.Clear();
        context.Response.StatusCode = status;
        context.Response.Headers["X-AppGW-Trace-Id"] = access.TransactionId;
        var pages = access.ListenerName is { } listener && _listeners.TryGetValue(listener, out var local) ? local : _global;
        if (pages.TryGetValue(status, out var html))
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength = html.Length;
            if (!HttpMethods.IsHead(context.Request.Method))
                await context.Response.Body.WriteAsync(html, context.RequestAborted);
        }
        else
        {
            var text = status switch
            {
                400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found",
                405 => "Method Not Allowed", 408 => "Request Timeout", 413 => "Payload Too Large",
                500 => "Internal Server Error", 502 => "Bad Gateway", 503 => "Service Unavailable", 504 => "Gateway Timeout",
                _ => "Gateway Error"
            };
            await context.Response.WriteAsync(text, context.RequestAborted);
        }
    }
}
