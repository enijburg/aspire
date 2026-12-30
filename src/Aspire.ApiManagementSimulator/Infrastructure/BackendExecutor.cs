using Aspire.GatewaySimulators;
using Yarp.ReverseProxy.Forwarder;

namespace Aspire.ApiManagementSimulator;

// YARP owns HTTP proxying. Policy code can select only registered destinations.
internal sealed class BackendExecutor(GatewayOptions options, IHttpForwarder forwarder, HttpMessageInvoker client)
{
    private static readonly PolicyTransformer Transformer = new();

    internal async Task ForwardAsync(HttpContext http)
    {
        var context = PolicyContext.Get(http);
        var destination = context.BackendId is { } id ? options.PolicyBackends[id] : options.BackendAddress!;
        var config = new ForwarderRequestConfig
        {
            ActivityTimeout = context.ForwardOptions?.Timeout ?? TimeSpan.FromSeconds(options.BackendTimeoutSeconds)
        };
        await forwarder.SendAsync(http, new Uri(destination).AbsoluteUri.TrimEnd('/') + "/", client, config, Transformer,
            http.RequestAborted);
    }

    private sealed class PolicyTransformer : HttpTransformer
    {
        public override ValueTask TransformRequestAsync(HttpContext httpContext, HttpRequestMessage proxyRequest,
            string destinationPrefix, CancellationToken cancellationToken) =>
            Default.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);

        public override async ValueTask<bool> TransformResponseAsync(HttpContext httpContext, HttpResponseMessage? proxyResponse,
            CancellationToken cancellationToken)
        {
            if (!await base.TransformResponseAsync(httpContext, proxyResponse, cancellationToken)) return false;
            if (proxyResponse is null) return true;
            return PolicyContext.Get(httpContext).OnBackendHeaders is { } process ? await process() : true;
        }
    }
}
