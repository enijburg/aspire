using Aspire.ApplicationGatewaySimulator.Features.BackendPools;
using Aspire.ApplicationGatewaySimulator.Features.BackendSettings;
using Aspire.ApplicationGatewaySimulator.Features.Diagnostics;
using Aspire.ApplicationGatewaySimulator.Features.Errors;
using Aspire.ApplicationGatewaySimulator.Features.ForwardedHeaders;
using Aspire.ApplicationGatewaySimulator.Features.Listeners;
using Aspire.ApplicationGatewaySimulator.Features.Redirection;
using Aspire.ApplicationGatewaySimulator.Features.RewriteRules;
using Aspire.ApplicationGatewaySimulator.Features.Routing;
using Aspire.ApplicationGatewaySimulator.Features.Waf;
using Aspire.GatewaySimulators;
using Yarp.ReverseProxy.Forwarder;

namespace Aspire.ApplicationGatewaySimulator.Features.Configuration;

internal static class ApplicationGatewayRuntime
{
    internal static async Task RunAsync(WebApplicationBuilder builder)
    {
        var config = GatewayConfiguration.Load(builder.Configuration);
        var rewrites = config.RewriteRuleFiles.ToDictionary(pair => pair.Key,
            pair => RewriteRuleSet.Load(pair.Value, config.SyntheticKeyHeader), StringComparer.OrdinalIgnoreCase);
        ConfigurationValidation.Validate(config, rewrites);
        var errors = new GatewayErrors(config);
        var waf = new WafPolicyRegistry(config);
        var router = new GatewayRouter(config);
        using var listeners = new ListenerTls();
        listeners.Configure(builder, config, router);
        builder.Services.AddHttpForwarder();
        builder.Services.AddSingleton(provider =>
            new BackendPoolRegistry(config, provider.GetRequiredService<ILogger<BackendPoolRegistry>>()));
        builder.Services.AddHostedService<BackendPoolRegistry>(provider => provider.GetRequiredService<BackendPoolRegistry>());
        GatewayRuntime.ConfigureTelemetry(builder);
        var app = builder.Build();
        GatewayRuntime.UseHealthListener(app, allowDataPlaneHttp: true);
        app.UseWebSockets();
        var pools = app.Services.GetRequiredService<BackendPoolRegistry>();
        var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
        app.Run(async context =>
        {
            var access = new GatewayAccessLog(context);
            try
            {
                await ProcessAsync(context, router, listeners, pools, rewrites, config, forwarder, errors, access, waf, app.Logger);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                access.ErrorInfo = "ClientDisconnected";
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException)
            {
                await errors.WriteAsync(context, access, StatusCodes.Status500InternalServerError, "GatewayInternalError");
            }
            finally
            {
                access.Complete(app.Logger, config.AccessLogsEnabled);
            }
        });
        await app.RunAsync();
    }

    private static async Task ProcessAsync(HttpContext context, GatewayRouter router, ListenerTls listeners,
        BackendPoolRegistry pools, Dictionary<string, RewriteRuleSet> rewrites, GatewayConfiguration config,
        IHttpForwarder forwarder, GatewayErrors errors, GatewayAccessLog access, WafPolicyRegistry waf, ILogger logger)
    {
        var protocol = context.Request.IsHttps ? ListenerProtocol.Https : ListenerProtocol.Http;
        var listener = router.FindListener(context.Connection.LocalPort, context.Request.Host.Host, protocol);
        var state = context.Request.IsHttps ? listeners.GetConnection(context) :
            listener is null ? null : new ConnectionState(listener.Value.Value.Listener, ClientAuthentication.None);
        access.ListenerName = state?.Listener ?? listener?.Value.Listener;
        access.RuleName = listener?.Key;
        // The HTTP Host must not switch the auth profile selected by TLS SNI.
        if (state is null || listener is null ||
            !string.Equals(state.Listener, listener.Value.Value.Listener, StringComparison.OrdinalIgnoreCase))
        {
            await errors.WriteAsync(context, access, StatusCodes.Status400BadRequest, "NoMatchingListener");
            return;
        }
        var certificate = context.Request.IsHttps ?
            await context.Connection.GetClientCertificateAsync(context.RequestAborted) : null;
        access.ClientCertificateVerification = state.Revoked ? "REVOKED" : state.Verified ? "SUCCESS" :
            state.Authentication == ClientAuthentication.Passthrough && certificate is not null ? "PASSTHROUGH" : "NONE";
        if (state.Authentication == ClientAuthentication.Strict && (!state.Verified || certificate is null))
        {
            await errors.WriteAsync(context, access, StatusCodes.Status400BadRequest,
                state.Revoked ? "ClientCertificateRevoked" : "ClientCertificateInvalid");
            return;
        }
        var rule = listener.Value.Value;
        var original = OriginalRequest.Capture(context);
        var target = GatewayRouter.FindTarget(rule, original.Path);
        // URL rewrite defers evaluation until the effective target is known;
        // header-only rewrite evaluates the incoming request before any mutation.
        var wafAfterRewrite = target?.RewriteRuleSet is { } initialSet && rewrites[initialSet].RewritesUrl;
        if (!wafAfterRewrite && await WafBlockedAsync(target)) return;
        // A redirect is a local response, never a backend request.
        if (target?.Redirect is { } initialRedirect)
        {
            Redirect(context, config.Redirects[initialRedirect], config);
            return;
        }
        if (target is null)
        {
            await errors.WriteAsync(context, access, StatusCodes.Status404NotFound, "NoMatchingRoute");
            return;
        }
        AzureHeaders.Apply(context, original, access.TransactionId);
        foreach (var header in rewrites.Values.SelectMany(set => set.CertificateHeaders).Distinct(StringComparer.OrdinalIgnoreCase))
            context.Request.Headers.Remove(header);
        if (config.SyntheticKeyHeader is { } identityHeader)
        {
            context.Request.Headers.Remove(identityHeader);
            var identity = certificate is null ? null : SyntheticKey.Read(certificate);
            if (identity is null)
            {
                await errors.WriteAsync(context, access, StatusCodes.Status403Forbidden, "SyntheticIdentityInvalid");
                return;
            }
            context.Request.Headers[identityHeader] = identity;
        }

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
            await errors.WriteAsync(context, access, StatusCodes.Status500InternalServerError, "RewriteFailure");
            return;
        }
        if (wafAfterRewrite && await WafBlockedAsync(target)) return;
        if (target is null)
        {
            await errors.WriteAsync(context, access, StatusCodes.Status404NotFound, "NoMatchingRoute");
            return;
        }
        if (target.Redirect is { } rewrittenRedirect)
        {
            Redirect(context, config.Redirects[rewrittenRedirect], config);
            return;
        }
        access.BackendPoolName = target.Pool;
        access.BackendSettingName = target.Settings;
        var pool = pools.Get(target);
        using var selection = pool.Choose(context);
        if (selection is null)
        {
            await errors.WriteAsync(context, access, StatusCodes.Status502BadGateway, "NoHealthyBackend");
            return;
        }
        var destination = selection.Member;
        access.BackendMember = destination.Name;
        selection.ScheduleCookie(context);
        var settings = pool.Settings;
        var transformer = new GatewayTransformer(original, state, certificate, applied, target, settings, destination.Address, access);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, selection.Lease.DrainToken);
        var result = await forwarder.SendAsync(context, destination.Address.AbsoluteUri.TrimEnd('/') + "/",
            destination.Client, new ForwarderRequestConfig
            {
                Version = System.Net.HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                ActivityTimeout = TimeSpan.FromSeconds(context.WebSockets.IsWebSocketRequest ?
                    settings.TimeoutSeconds : Math.Max(100, settings.TimeoutSeconds + 1))
            }, transformer, lifetime.Token);
        if (result != ForwarderError.None)
        {
            if (context.RequestAborted.IsCancellationRequested)
                access.ErrorInfo = selection.Lease.DrainToken.IsCancellationRequested ? "DrainExpired" : "ClientDisconnected";
            else
                await errors.WriteAsync(context, access, transformer.Deadline.Expired ?
                    StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway,
                    selection.Lease.DrainToken.IsCancellationRequested ? "DrainExpired" :
                    transformer.Deadline.Expired ? "BackendTimeout" : "BackendForwardingFailure");
        }

        async Task<bool> WafBlockedAsync(Target? effectiveTarget)
        {
            try
            {
                var decision = await waf.EvaluateAsync(context, rule.Listener, effectiveTarget, access, logger);
                if (decision == WafDecision.Allowed) return false;
                await errors.WriteAsync(context, access,
                    decision == WafDecision.RequestTooLarge ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status403Forbidden,
                    decision == WafDecision.RequestTooLarge ? "WafRequestBodySize" : "WafBlocked");
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                await errors.WriteAsync(context, access, StatusCodes.Status500InternalServerError, "WafEvaluationFailure");
            }
            return true;
        }
    }

    private static void Redirect(HttpContext context, RedirectOptions redirect, GatewayConfiguration config)
    {
        context.Response.StatusCode = redirect.StatusCode;
        context.Response.Headers.Location = GatewayRedirect.Location(context.Request, redirect, config);
    }
}
