using Aspire.GatewaySimulators;

namespace Aspire.ApplicationGatewaySimulator.Features.Configuration;

internal static class LegacyGateway
{
    internal static Task RunAsync(string[] args) => GatewayRuntime.RunAsync(args,
    options =>
    {
        if (options.SyntheticKeyHeader is not null && !options.RequireClientCertificate)
        {
            throw new InvalidOperationException("Synthetic identity extraction requires mutual TLS.");
        }
    },
    (app, options) =>
    {
        if (options.SyntheticKeyHeader is not { } header)
        {
            return;
        }

        app.Use(async (context, next) =>
        {
            // Always discard caller input before the trusted identity is established.
            context.Request.Headers.Remove(header);
            var certificate = await context.Connection.GetClientCertificateAsync(context.RequestAborted);
            var key = certificate is null ? null : SyntheticKey.Read(certificate);
            if (key is null)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            context.Request.Headers[header] = key;
            await next(context);
        });
    });
}
