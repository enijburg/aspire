using System.Collections.Concurrent;
using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Testing.MSTest;

/// <summary>
/// Manages the lifecycle of an Aspire integration test, supporting both
/// <em>AppHost mode</em> (launched by the Aspire orchestrator) and <em>standalone mode</em>
/// (launched from Test Explorer, ReSharper, or CI via
/// <see cref="DistributedApplicationTestingBuilder"/>).
/// </summary>
/// <remarks>
/// <para>
/// Create an instance using <see cref="CreateBuilder()"/> and the fluent
/// <see cref="AspireIntegrationTestHostBuilder"/> API, then call
/// <see cref="StartAsync(CancellationToken)"/> to start the host.
/// </para>
/// <para>
/// In AppHost mode the host uses Aspire service-discovery URIs for named
/// <see cref="HttpClient"/> instances. In standalone mode a
/// <see cref="DistributedApplication"/> is built and started, resource endpoints are
/// resolved directly, and the lightweight <see cref="IHost"/> receives direct URIs
/// instead.
/// </para>
/// </remarks>
public sealed class AspireIntegrationTestHost : IHost, IAsyncDisposable
{
    private readonly AspireIntegrationTestHostOptions _options;
    private DistributedApplication? _app;
    private IHost? _host;
    private ILoggerFactory? _standaloneLoggerFactory;
    private ConcurrentQueue<string>? _startupLogBuffer;
    private TestContextLoggerProvider? _startupLogProvider;
    private bool _started;

    internal AspireIntegrationTestHost(AspireIntegrationTestHostOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// <see langword="true"/> when the test is running in standalone mode (the AppHost
    /// marker is absent in automatic mode).
    /// </summary>
    public bool IsStandalone { get; private set; }

    /// <summary>
    /// Returns the log output captured during startup and switches subsequent
    /// logging to <see cref="Console.Out"/> where MSTest captures it per-test.
    /// Call this at the <strong>end</strong> of <c>[ClassInitialize]</c> and write
    /// the result to <c>TestContext</c> so startup logs appear in the class-level
    /// test detail summary rather than leaking into the first test method.
    /// </summary>
    /// <returns>
    /// The buffered startup log text, or <see cref="string.Empty"/> when not in
    /// standalone mode.
    /// </returns>
    public string FlushStartupLog()
    {
        _startupLogProvider?.StopBuffering();
        return _startupLogBuffer is not null
            ? string.Join(Environment.NewLine, _startupLogBuffer)
            : string.Empty;
    }

    /// <summary>
    /// The service provider from the lightweight host, providing access to
    /// <see cref="IHttpClientFactory"/>, <see cref="ILoggerFactory"/>, and other
    /// registered services.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when accessed before <see cref="AspireIntegrationTestHostBuilder.BuildAsync"/>
    /// has completed.
    /// </exception>
    public IServiceProvider Services => _host?.Services ?? throw new InvalidOperationException(
        "Host not built. Use AspireIntegrationTestHost.CreateBuilder().BuildAsync() to build the host.");

    /// <summary>
    /// Starts the lightweight host. Call this after obtaining the host from
    /// <see cref="AspireIntegrationTestHostBuilder.BuildAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the start operation.</param>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_host is null)
        {
            throw new InvalidOperationException(
                "Host not built. Use AspireIntegrationTestHost.CreateBuilder().BuildAsync() to build the host.");
        }

        if (!_started)
        {
            await _host.StartAsync(cancellationToken);
            _started = true;
        }
    }

    /// <summary>
    /// Stops the lightweight host and, if running in standalone mode, the
    /// <see cref="DistributedApplication"/>.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the stop operation.</param>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_host is not null && _started)
        {
            await _host.StopAsync(cancellationToken);
            _started = false;
        }

        if (_app is not null)
        {
            await _app.StopAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Creates an <see cref="HttpClient"/> for the named resource, backed by the
    /// <see cref="IHttpClientFactory"/> registered in the lightweight host.
    /// </summary>
    public HttpClient CreateClient(string serviceName)
    {
        var factory = Services.GetRequiredService<IHttpClientFactory>();
        return factory.CreateClient(serviceName);
    }

    /// <summary>
    /// Creates a new <see cref="AspireIntegrationTestHostBuilder"/> for configuring and
    /// building an <see cref="AspireIntegrationTestHost"/>.
    /// </summary>
    /// <returns>A new builder instance.</returns>
    public static AspireIntegrationTestHostBuilder CreateBuilder() => new();

    /// <inheritdoc />
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_started)
            {
                await StopAsync();
            }
        }
        finally
        {
            try
            {
                _host?.Dispose();
            }
            finally
            {
                _host = null;
                try
                {
                    if (_app is not null)
                    {
                        await _app.DisposeAsync();
                    }
                }
                finally
                {
                    _app = null;
                    _standaloneLoggerFactory?.Dispose();
                    _standaloneLoggerFactory = null;
                }
            }
        }
    }

    // ─── Internal build logic (called by AspireIntegrationTestHostBuilder) ───

    internal async Task BuildInternalAsync(CancellationToken cancellationToken)
    {
        // ── 1. Mode detection ────────────────────────────────────────────
        cancellationToken.ThrowIfCancellationRequested();
        IsStandalone = _options.ExecutionMode switch
        {
            IntegrationTestExecutionMode.Standalone => true,
            IntegrationTestExecutionMode.AppHost => false,
            _ => !string.Equals(Environment.GetEnvironmentVariable("ASPIRE_INTEGRATION_TEST_MODE"),
                "apphost", StringComparison.OrdinalIgnoreCase)
        };

        Dictionary<string, Uri>? resolvedEndpoints = null;

        // ── 2. Standalone path ───────────────────────────────────────────
        if (IsStandalone)
        {
            if (_options.CreateStandaloneBuilder is null)
            {
                throw new InvalidOperationException(
                    "Running in standalone mode but no standalone builder factory was provided.");
            }

            var testingBuilder = await _options.CreateStandaloneBuilder(cancellationToken).WaitAsync(cancellationToken);

            // Allow the consumer to further configure the builder.
            _options.ConfigureStandaloneBuilder?.Invoke(testingBuilder);

            // Route all DA logs (including resource stdout) through our synchronous
            // TestContextLoggerProvider so they are written immediately rather than
            // arriving asynchronously via the DA's default console logger.
            // A buffer captures the startup output so the test can later write it
            // to TestContext for proper attribution in the test detail summary.
            _startupLogBuffer = new ConcurrentQueue<string>();
            _startupLogProvider = new TestContextLoggerProvider(_startupLogBuffer);
            _standaloneLoggerFactory = LoggerFactory.Create(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Information);
                logging.AddProvider(_startupLogProvider);
            });

            testingBuilder.Services.AddLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(new ForwardingLoggerProvider(_standaloneLoggerFactory));
                logging.AddFilter("Aspire.Hosting.Dcp", LogLevel.Warning);
            });

            _app = await testingBuilder.BuildAsync(cancellationToken);

            await _app.StartAsync(cancellationToken);

            // Wait for named resources to become healthy and resolve their endpoints.
            resolvedEndpoints = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
            foreach (var resource in _options.Resources)
            {
                await _app.ResourceNotifications.WaitForResourceHealthyAsync(resource.Name, cancellationToken: cancellationToken);

                resolvedEndpoints[resource.EffectiveClientName] = ResolveEndpoint(_app, resource);
            }
        }

        // ── 3. Lightweight IHost construction ────────────────────────────
        var hostBuilder = Host.CreateApplicationBuilder();

        if (!IsStandalone)
        {
            // Apply service defaults (service discovery, resilience, OTLP, etc.)
            _options.ConfigureServiceDefaults?.Invoke(hostBuilder);
        }
        else
        {
            // Reuse the same buffered provider so that lightweight-host logs
            // (e.g. Lifetime "Application started") are also captured during
            // ClassInitialize and don't leak into the first test method.
            hostBuilder.Logging.ClearProviders();
            hostBuilder.Logging.AddProvider(_startupLogProvider!);
        }

        // Register OpenTelemetry tracing for the requested activity sources.
        if (_options.ActivitySourceNames.Count > 0)
        {
            hostBuilder.Services.AddOpenTelemetry()
                .WithTracing(tracing =>
                {
                    foreach (var name in _options.ActivitySourceNames)
                    {
                        tracing.AddSource(name);
                    }
                });
        }

        // The default HTTP handler validates the server certificate. Only the named
        // client that explicitly requests a development bypass can disable validation.
        foreach (var resource in _options.Resources)
        {
            Uri address;
            if (IsStandalone && resolvedEndpoints is not null
                             && resolvedEndpoints.TryGetValue(resource.EffectiveClientName, out var directUri))
            {
                address = directUri;
            }
            else
            {
                var discoveryHost = resource.HandlerFactory is not null &&
                    resource.EndpointName is { } endpoint &&
                    endpoint is not ("http" or "https")
                    ? $"_{endpoint}.{resource.Name}" : resource.Name;
                address = new Uri($"{resource.SchemePreference}://{discoveryHost}");
            }

            var client = hostBuilder.Services.AddHttpClient(resource.EffectiveClientName,
                http => http.BaseAddress = address);
            if (resource.HandlerFactory is { } handlerFactory)
            {
                client.ConfigurePrimaryHttpMessageHandler(handlerFactory);
            }
            else if (resource.AllowInsecureDevelopmentCertificate)
            {
                client.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                });
            }
        }

        _host = hostBuilder.Build();
    }

    // ─── Private helpers ─────────────────────────────────────────────────

    private static Uri ResolveEndpoint(DistributedApplication app, ResourceEndpoint resource)
    {
        if (resource.HandlerFactory is not null && resource.EndpointName is { } explicitEndpoint)
        {
            return app.GetEndpoint(resource.Name, explicitEndpoint);
        }

        // Aspire implements HTTPS-first endpoint selection with HTTP fallback.
        if (resource.EndpointName is null &&
            resource.SchemePreference.StartsWith("https", StringComparison.OrdinalIgnoreCase))
        {
            return app.GetEndpoint(resource.Name);
        }

        // Preserve custom endpoint and HTTP-first behavior.
        var endpointName = resource.EndpointName ?? "http";
        try
        {
            return app.GetEndpoint(resource.Name, endpointName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            var fallback = string.Equals(endpointName, "https", StringComparison.OrdinalIgnoreCase)
                ? "http" : "https";
            return app.GetEndpoint(resource.Name, fallback);
        }
    }
}
