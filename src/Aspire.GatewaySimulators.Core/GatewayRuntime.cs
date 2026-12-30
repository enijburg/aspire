using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace Aspire.GatewaySimulators;

/// <summary>Shared, independently runnable reverse-proxy plumbing for the simulators.</summary>
public static class GatewayRuntime
{
    /// <summary>Builds and runs one configured reverse proxy with its own middleware.</summary>
    public static async Task RunAsync(string[] args, Action<GatewayOptions> configure,
        Action<IApplicationBuilder, GatewayOptions> configurePipeline, string? policyTelemetryName = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        var options = builder.Configuration.GetSection("Gateway").Get<GatewayOptions>() ?? new();
        configure(options);
        Validate(options);

        using var tls = new GatewayTls();
        tls.Configure(builder, options);
        var configureBackend = tls.CreateBackendConfiguration(options);
        var backend = new Uri(options.BackendAddress!, UriKind.Absolute);
        var destination = backend.AbsoluteUri.TrimEnd('/') + "/";
        var pattern = options.RoutePrefix.TrimEnd('/') + "/{**catch-all}";

        builder.Services.AddReverseProxy()
            .LoadFromMemory(
                [new RouteConfig { RouteId = "gateway", ClusterId = "backend", Match = new RouteMatch { Path = pattern } }],
                [new ClusterConfig
                {
                    ClusterId = "backend",
                    Destinations = new Dictionary<string, DestinationConfig>
                    {
                        ["primary"] = new() { Address = destination }
                    },
                    HttpRequest = new ForwarderRequestConfig
                    {
                        ActivityTimeout = TimeSpan.FromSeconds(options.BackendTimeoutSeconds)
                    }
                }])
            .ConfigureHttpClient((_, handler) => configureBackend(handler));

        ConfigureTelemetry(builder, policyTelemetryName);
        var app = builder.Build();
        UseHealthListener(app);
        // Only a matched YARP route executes gateway authentication and policies.
        app.MapReverseProxy(proxy =>
        {
            configurePipeline(proxy, options);
            proxy.UseSessionAffinity();
            proxy.UseLoadBalancing();
            proxy.UsePassiveHealthChecks();
        });
        await app.RunAsync();
    }

    /// <summary>Runs a policy-directed gateway using YARP direct forwarding and shared TLS configuration.</summary>
    public static async Task RunDirectAsync(string[] args, Action<GatewayOptions> configure,
        Func<GatewayOptions, IHttpForwarder, HttpMessageInvoker, ILogger, RequestDelegate> createHandler,
        string? policyTelemetryName = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        var options = builder.Configuration.GetSection("Gateway").Get<GatewayOptions>() ?? new();
        configure(options);
        Validate(options);
        using var tls = new GatewayTls();
        tls.Configure(builder, options);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(options.BackendTimeoutSeconds)
        };
        using var client = new HttpMessageInvoker(handler);
        tls.CreateBackendConfiguration(options)(handler);
        builder.Services.AddHttpForwarder();
        ConfigureTelemetry(builder, policyTelemetryName);
        var app = builder.Build();
        UseHealthListener(app);
        var execute = createHandler(options, app.Services.GetRequiredService<IHttpForwarder>(), client, app.Logger);
        app.Map(options.RoutePrefix.TrimEnd('/') + "/{**catch-all}", execute);
        await app.RunAsync();
    }

    /// <summary>Configures OpenTelemetry using the standard Aspire OTLP environment variables.</summary>
    public static void ConfigureTelemetry(WebApplicationBuilder builder, string? policyTelemetryName = null)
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
                if (policyTelemetryName is not null)
                {
                    tracing.AddSource(policyTelemetryName);
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddRuntimeInstrumentation();
                if (policyTelemetryName is not null)
                {
                    metrics.AddMeter(policyTelemetryName);
                }
            });

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            telemetry.UseOtlpExporter();
        }
    }

    /// <summary>Prevents unauthenticated health-plane traffic from reaching data-plane middleware.</summary>
    public static void UseHealthListener(WebApplication app)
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

            if (!context.Request.IsHttps)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await next(context);
        });
    }

    internal static void Validate(GatewayOptions options)
    {
        ValidateBackendAddress(options, options.BackendAddress);
        foreach (var address in options.PolicyBackends.Values) ValidateBackendAddress(options, address);
        if (options.BackendTimeoutSeconds is < 1 or > 600 ||
            !options.RoutePrefix.StartsWith('/') || options.RoutePrefix.Contains('{') ||
            options.RoutePrefix.Contains('}') || options.RoutePrefix.Contains('?'))
        {
            throw new InvalidOperationException("Invalid route prefix or backend timeout.");
        }
        if (options.SyntheticKeyHeader is not null &&
            (!SyntheticKey.IsHeaderName(options.SyntheticKeyHeader) ||
             !options.SyntheticKeyHeader.StartsWith("X-", StringComparison.OrdinalIgnoreCase) ||
             options.SyntheticKeyHeader.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Synthetic key header must be a dedicated X- header.");
        }
    }
    private static void ValidateBackendAddress(GatewayOptions options, string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var backend) ||
            (backend.Scheme != "https" && backend.Scheme != "http") ||
            !string.IsNullOrEmpty(backend.UserInfo) || !string.IsNullOrEmpty(backend.Fragment) ||
            !string.IsNullOrEmpty(backend.Query))
        {
            throw new InvalidOperationException("A valid absolute HTTP(S) backend address is required.");
        }
        if (backend.Scheme == "http" && !options.AllowInsecureHttpBackend)
        {
            throw new InvalidOperationException("Plaintext HTTP backends require explicit local-test opt-in.");
        }
        if (backend.Scheme != "https" &&
            (!string.IsNullOrWhiteSpace(options.BackendCa) ||
             !string.IsNullOrWhiteSpace(options.BackendClientCertificate) ||
             !string.IsNullOrWhiteSpace(options.BackendClientKey)))
        {
            throw new InvalidOperationException("Backend TLS options require an HTTPS backend.");
        }
    }
}
