using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Aspire.GatewaySimulators;

/// <summary>Shared telemetry and health-plane isolation for the simulators.</summary>
public static class GatewayRuntime
{
    /// <summary>Configures OpenTelemetry using the standard Aspire OTLP environment variables.</summary>
    public static void ConfigureTelemetry(WebApplicationBuilder builder, string? telemetryName = null)
    {
        builder.Logging.AddOpenTelemetry(options =>
        {
            options.IncludeFormattedMessage = true;
            options.IncludeScopes = true;
        });

        var telemetry = builder.Services.AddOpenTelemetry()
            .WithTracing(tracing =>
            {
                tracing.AddAspNetCoreInstrumentation(options =>
                    options.Filter = context => context.Connection.LocalPort != GatewayTls.HealthPort)
                    .AddHttpClientInstrumentation();
                if (telemetryName is not null)
                {
                    tracing.AddSource(telemetryName);
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddRuntimeInstrumentation();
                if (telemetryName is not null)
                {
                    metrics.AddMeter(telemetryName);
                }
            });

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            telemetry.UseOtlpExporter();
        }
    }

    /// <summary>Prevents unauthenticated health-plane traffic from reaching data-plane middleware.</summary>
    public static void UseHealthListener(WebApplication app, bool allowDataPlaneHttp = false)
    {
        app.Use(async (context, next) =>
        {
            if (context.Connection.LocalPort == GatewayTls.HealthPort)
            {
                if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/health")
                {
                    await context.Response.WriteAsync("Healthy", context.RequestAborted);
                }
                else
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                }
                return;
            }

            if (!allowDataPlaneHttp && !context.Request.IsHttps)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await next(context);
        });
    }
}
