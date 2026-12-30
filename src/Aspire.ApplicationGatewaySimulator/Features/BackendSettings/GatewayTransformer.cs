using System.Security.Cryptography.X509Certificates;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.Diagnostics;
using Aspire.ApplicationGatewaySimulator.Features.ForwardedHeaders;
using Aspire.ApplicationGatewaySimulator.Features.Listeners;
using Aspire.ApplicationGatewaySimulator.Features.RewriteRules;
using Aspire.ApplicationGatewaySimulator.Features.Routing;
using Yarp.ReverseProxy.Forwarder;

namespace Aspire.ApplicationGatewaySimulator.Features.BackendSettings;

internal sealed class GatewayTransformer(OriginalRequest original, ConnectionState state, X509Certificate2? certificate,
    IReadOnlyList<RewriteRuleSet> rewrites, Target target, BackendSettingsOptions settings, Uri destination, GatewayAccessLog access) : HttpTransformer
{
    internal DeadlineState Deadline { get; } = new();

    public override async ValueTask TransformRequestAsync(HttpContext httpContext, HttpRequestMessage proxyRequest,
        string destinationPrefix, CancellationToken cancellationToken)
    {
        await base.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);
        proxyRequest.Headers.Host = BackendTransport.SelectHost(settings, destination, original.Host);
        proxyRequest.Options.Set(ResponseDeadlineHandler.StateKey, Deadline);
        var path = BackendTransport.OverridePath(httpContext.Request.Path.Value ?? "/", target.MatchedPattern, settings.PathOverride);
        proxyRequest.RequestUri = RequestUtilities.MakeDestinationAddress(destinationPrefix, new PathString(path),
            httpContext.Request.QueryString);
    }

    public override async ValueTask<bool> TransformResponseAsync(HttpContext httpContext, HttpResponseMessage? proxyResponse,
        CancellationToken cancellationToken)
    {
        var forward = await base.TransformResponseAsync(httpContext, proxyResponse, cancellationToken);
        if (proxyResponse is not null)
        {
            access.BackendStatus = (int)proxyResponse.StatusCode;
            foreach (var rewrite in rewrites) rewrite.ApplyResponse(httpContext, original, state, certificate);
        }
        return forward;
    }
}
