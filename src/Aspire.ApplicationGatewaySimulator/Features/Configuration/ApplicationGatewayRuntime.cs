using Aspire.ApplicationGatewaySimulator.Features.BackendPools;
using Aspire.ApplicationGatewaySimulator.Features.BackendSettings;
using Aspire.ApplicationGatewaySimulator.Features.ForwardedHeaders;
using Aspire.ApplicationGatewaySimulator.Features.Listeners;
using Aspire.ApplicationGatewaySimulator.Features.RewriteRules;
using Aspire.ApplicationGatewaySimulator.Features.Routing;
using Aspire.GatewaySimulators;
using Yarp.ReverseProxy.Forwarder;

namespace Aspire.ApplicationGatewaySimulator.Features.Configuration;

internal static class ApplicationGatewayRuntime
{
    internal static async Task RunAsync(WebApplicationBuilder builder)
    {
        var legacy = builder.Configuration.GetSection("Gateway").Get<GatewayOptions>() ?? new();
        var config = GatewayConfiguration.Load(builder.Configuration, legacy);
        var rewrites = config.RewriteRuleFiles.ToDictionary(pair => pair.Key,
            pair => RewriteRuleSet.Load(pair.Value, legacy.SyntheticKeyHeader), StringComparer.OrdinalIgnoreCase);
        ConfigurationValidation.Validate(config, legacy, rewrites);
        var router = new GatewayRouter(config);
        using var listeners = new ListenerTls();
        listeners.Configure(builder, config, router);
        builder.Services.AddHttpForwarder();
        builder.Services.AddSingleton(provider =>
            new BackendPoolRegistry(config, provider.GetRequiredService<ILogger<BackendPoolRegistry>>()));
        builder.Services.AddHostedService<BackendPoolRegistry>(provider => provider.GetRequiredService<BackendPoolRegistry>());
        GatewayRuntime.ConfigureTelemetry(builder);
        var app = builder.Build();
        GatewayRuntime.UseHealthListener(app);
        var pools = app.Services.GetRequiredService<BackendPoolRegistry>();
        var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
        app.Run(context => ProcessAsync(context, router, listeners, pools, rewrites, legacy, forwarder));
        await app.RunAsync();
    }

    private static async Task ProcessAsync(HttpContext context, GatewayRouter router, ListenerTls listeners,
        BackendPoolRegistry pools, Dictionary<string, RewriteRuleSet> rewrites, GatewayOptions legacy,
        IHttpForwarder forwarder)
    {
        var state = listeners.GetConnection(context);
        var listener = router.FindListener(context.Connection.LocalPort, context.Request.Host.Host);
        // Do not allow the request Host to select a different authentication profile than the TLS SNI.
        if (state is null || listener is null ||
            !string.Equals(state.Listener, listener.Value.Value.Listener, StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var certificate = await context.Connection.GetClientCertificateAsync(context.RequestAborted);
        if (state.Authentication == ClientAuthentication.Strict && (!state.Verified || certificate is null))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var rule = listener.Value.Value;
        var original = OriginalRequest.Capture(context);
        AzureHeaders.Apply(context, original);
        foreach (var header in rewrites.Values.SelectMany(set => set.CertificateHeaders).Distinct(StringComparer.OrdinalIgnoreCase))
            context.Request.Headers.Remove(header);
        if (legacy.SyntheticKeyHeader is { } identityHeader)
        {
            context.Request.Headers.Remove(identityHeader);
            var identity = certificate is null ? null : SyntheticKey.Read(certificate);
            if (identity is null)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            context.Request.Headers[identityHeader] = identity;
        }

        var target = GatewayRouter.FindTarget(rule, original.Path);
        var applied = new List<RewriteRuleSet>();
        try
        {
            while (target is not null && target.RewriteRuleSet is { } name)
            {
                var set = rewrites[name];
                if (applied.Contains(set))
                    throw new InvalidOperationException("Rewrite path-map cycle.");
                applied.Add(set);
                if (!set.ApplyRequest(context, original, state, certificate)) break;
                var next = GatewayRouter.FindTarget(rule, context.Request.Path.Value ?? "/");
                if (next == target || (next is not null &&
                    string.Equals(next.RewriteRuleSet, name, StringComparison.OrdinalIgnoreCase)))
                {
                    target = next;
                    break;
                }
                target = next;
                if (applied.Count >= 16) throw new InvalidOperationException("Rewrite path-map limit exceeded.");
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return;
        }
        if (target is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var pool = pools.Get(target);
        var destination = pool.Choose();
        if (destination is null)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }
        var settings = pool.Settings;
        var transformer = new GatewayTransformer(original, state, certificate, applied, target, settings, destination.Address);
        var result = await forwarder.SendAsync(context, destination.Address.AbsoluteUri.TrimEnd('/') + "/",
            destination.Client, new ForwarderRequestConfig
            {
                Version = System.Net.HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                ActivityTimeout = TimeSpan.FromSeconds(Math.Max(100, settings.TimeoutSeconds + 1))
            }, transformer, context.RequestAborted);
        if (result != ForwarderError.None && !context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = transformer.Deadline.Expired ?
                StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway;
        }
    }
}
