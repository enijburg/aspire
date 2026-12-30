using Aspire.ApiManagementSimulator;
using Aspire.GatewaySimulators;

InboundPolicy? policy = null;
PolicyServices? services = null;
try
{
    await GatewayRuntime.RunDirectAsync(args,
        options =>
        {
            services = new PolicyServices(options, TimeProvider.System);
            policy = InboundPolicy.Load(options.PolicyFile, options.SyntheticKeyHeader, signingKeyFile: options.JwtSigningKeyFile,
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
        },
        (options, forwarder, client, logger) =>
        {
            var executor = new BackendExecutor(options, forwarder, client);
            foreach (var description in policy!.Describe()) PolicyStartupLog.EffectivePolicy(logger, description);
            var allowed = options.AllowedSyntheticKeys?.Split(',').ToHashSet(StringComparer.Ordinal);
            return async context =>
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

                await policy!.ExecuteAsync(context, () => executor.ForwardAsync(context), supportsResponseHook: true);
            };
        }, PolicyPipeline.TelemetryName);
}
finally
{
    if (services is not null) await services.DisposeAsync();
}


internal static partial class PolicyStartupLog
{
    [LoggerMessage(EventId = 100, Level = LogLevel.Information, Message = "Effective policy: {PolicyDescription}")]
    internal static partial void EffectivePolicy(ILogger logger, string policyDescription);
}
