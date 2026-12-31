using Aspire.GatewaySimulators;
using Yarp.ReverseProxy.Forwarder;

namespace Aspire.ApiManagementSimulator;

internal static class ApiManagementRuntime
{
    internal static async Task RunAsync(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var options = builder.Configuration.GetSection("Gateway").Get<ApimGatewayOptions>() ?? new();
        ValidateSyntheticIdentity(options);

        await using var services = new PolicyServices(options, TimeProvider.System);
        var policy = InboundPolicy.Load(options.PolicyFile, options.SyntheticKeyHeader, signingKeyFile: options.JwtSigningKeyFile,
            options: options, services: services);
        if (policy.BackendAddress is { } backend)
        {
            if (options.BackendAddress is not null &&
                !string.Equals(options.BackendAddress.TrimEnd('/'), backend.TrimEnd('/'), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The policy and hosting backend addresses disagree.");
            }
            options.BackendAddress = backend;
        }

        ApimConfigurationValidation.Validate(options);
        using var tls = new GatewayTls();
        tls.Configure(builder, options);
        var handler = tls.CreateTransport(options.BackendCa, options.BackendClientCertificate,
            options.BackendClientKey, TimeSpan.FromSeconds(options.BackendTimeoutSeconds));
        handler.EnableMultipleHttp2Connections = true;
        using var client = new HttpMessageInvoker(handler);

        builder.Services.AddHttpForwarder();
        GatewayRuntime.ConfigureTelemetry(builder, PolicyPipeline.TelemetryName);
        var app = builder.Build();
        GatewayRuntime.UseHealthListener(app);
        var executor = new BackendExecutor(options, app.Services.GetRequiredService<IHttpForwarder>(), client);
        foreach (var description in policy.Describe()) PolicyStartupLog.EffectivePolicy(app.Logger, description);
        var allowed = options.AllowedSyntheticKeys?.Split(',').ToHashSet(StringComparer.Ordinal);

        RequestDelegate execute = async context =>
        {
            if (options.SyntheticKeyHeader is { } header)
            {
                var values = context.Request.Headers[header];
                if (values.Count != 1 || !SyntheticKey.IsValid(values[0]) ||
                    (allowed is not null && !allowed.Contains(values[0]!)))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }

            await policy.ExecuteAsync(context, () => executor.ForwardAsync(context), supportsResponseHook: true);
        };
        app.Map(options.RoutePrefix.TrimEnd('/') + "/{**catch-all}", execute);
        await app.RunAsync();
    }

    private static void ValidateSyntheticIdentity(ApimGatewayOptions options)
    {
        if (options.SyntheticKeyHeader is not null &&
            (!options.RequireClientCertificate || string.IsNullOrWhiteSpace(options.TrustedClientCertificate)))
        {
            throw new InvalidOperationException("Synthetic identity requires mutual TLS and an explicitly pinned ingress certificate.");
        }
        if (options.AllowedSyntheticKeys is not null &&
            (options.SyntheticKeyHeader is null || options.AllowedSyntheticKeys.Split(',').Any(key => !SyntheticKey.IsValid(key))))
        {
            throw new InvalidOperationException("Invalid synthetic key allowlist.");
        }
    }
}

internal static partial class PolicyStartupLog
{
    [LoggerMessage(EventId = 100, Level = LogLevel.Information, Message = "Effective policy: {PolicyDescription}")]
    internal static partial void EffectivePolicy(ILogger logger, string policyDescription);
}
