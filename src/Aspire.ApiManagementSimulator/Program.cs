using Aspire.ApiManagementSimulator;
using Aspire.GatewaySimulators;

InboundPolicy? policy = null;

await GatewayRuntime.RunAsync(args,
    options =>
    {
        policy = InboundPolicy.Load(options.PolicyFile, options.SyntheticKeyHeader, signingKeyFile: options.JwtSigningKeyFile);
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
    (app, options) =>
    {
        var allowed = options.AllowedSyntheticKeys?.Split(',').ToHashSet(StringComparer.Ordinal);
        app.Use(async (context, next) =>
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

            if (await policy!.ApplyAsync(context))
            {
                await next(context);
            }
        });
    }, PolicyPipeline.TelemetryName);
