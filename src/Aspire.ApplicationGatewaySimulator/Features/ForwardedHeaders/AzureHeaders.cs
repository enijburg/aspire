using System.Diagnostics;
using Microsoft.AspNetCore.Http.Features;

namespace Aspire.ApplicationGatewaySimulator.Features.ForwardedHeaders;

internal sealed record OriginalRequest(string Host, string Path, string Query, string Url)
{
    internal static OriginalRequest Capture(HttpContext context)
    {
        var request = context.Request;
        var rawTarget = request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
        return new(request.Host.Value ?? "", request.Path.Value ?? "/", request.QueryString.Value ?? "",
            string.IsNullOrEmpty(rawTarget) ? (request.PathBase + request.Path + request.QueryString) : rawTarget);
    }
}

internal static class AzureHeaders
{
    private static readonly HashSet<string> Generated = new(StringComparer.OrdinalIgnoreCase)
    {
        "X-Forwarded-For", "X-Forwarded-Port", "X-Forwarded-Proto", "X-Original-Host",
        "X-Original-URL", "X-AppGW-Trace-Id", "X-Forwarded-Host", "X-Forwarded-Prefix",
        "X-Azure-Ja4-Fingerprint", "Forwarded"
    };

    internal static bool IsGenerated(string header) => Generated.Contains(header);

    internal static void Apply(HttpContext context, OriginalRequest original)
    {
        var headers = context.Request.Headers;
        // Never allow caller-controlled forwarding metadata to masquerade as gateway-generated data.
        foreach (var header in Generated) headers.Remove(header);
        var ip = context.Connection.RemoteIpAddress;
        if (ip is not null)
        {
            var address = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
            headers["X-Forwarded-For"] = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ?
                $"[{address}]:{context.Connection.RemotePort}" : $"{address}:{context.Connection.RemotePort}";
        }
        headers["X-Forwarded-Port"] =
            context.Connection.LocalPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        headers["X-Forwarded-Proto"] = "https";
        headers["X-Original-Host"] = original.Host;
        headers["X-Original-URL"] = original.Url;
        var trace = Activity.Current?.TraceId.ToHexString() ?? Guid.NewGuid().ToString("N");
        headers["X-AppGW-Trace-Id"] = trace;
        Activity.Current?.SetTag("appgw.trace_id", trace);
    }
}
