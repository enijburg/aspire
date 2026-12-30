using Aspire.Hosting.Testing;
using Microsoft.Extensions.Hosting;

namespace Aspire.Testing.MSTest;

/// <summary>
/// A builder for creating and configuring an <see cref="AspireIntegrationTestHost"/>.
/// Obtain an instance via <see cref="AspireIntegrationTestHost.CreateBuilder()"/>.
/// </summary>
public sealed class AspireIntegrationTestHostBuilder
{
    private readonly List<ResourceEndpoint> _resources = [];
    private readonly List<string> _activitySourceNames = [];
    private IntegrationTestExecutionMode _executionMode;
    private TimeSpan _startupTimeout = TimeSpan.FromMinutes(3);
    private Func<CancellationToken, Task<IDistributedApplicationTestingBuilder>>? _createStandaloneBuilder;
    private Action<IDistributedApplicationTestingBuilder>? _configureStandaloneBuilder;
    private Action<IHostApplicationBuilder>? _configureServiceDefaults;

    /// <summary>
    /// Adds a resource endpoint to register a named <see cref="HttpClient"/> for.
    /// In standalone mode the host also waits for the resource to become healthy and resolves its endpoint.
    /// </summary>
    /// <param name="name">The Aspire resource name (e.g. <c>"api-one"</c>).</param>
    /// <param name="schemePreference">
    /// The scheme prefix used for service-discovery URIs when running under an AppHost
    /// (e.g. <c>"https+http"</c>). Defaults to <c>"https+http"</c>.
    /// </param>
    /// <param name="endpointName">
    /// Optional explicit endpoint name to resolve in standalone mode. When
    /// <see langword="null"/> the endpoint name is derived from
    /// <paramref name="schemePreference"/>.
    /// </param>
    /// <param name="allowInsecureDevelopmentCertificate">Explicitly disable certificate validation for this local named client only.</param>
    /// <returns>This builder for chaining.</returns>
    public AspireIntegrationTestHostBuilder WithResource(
        string name,
        string schemePreference = "https+http",
        string? endpointName = null,
        bool allowInsecureDevelopmentCertificate = false)
    {
        _resources.Add(new ResourceEndpoint(name, schemePreference, endpointName)
        {
            AllowInsecureDevelopmentCertificate = allowInsecureDevelopmentCertificate
        });
        return this;
    }

    /// <summary>
    /// Registers an independent named HTTP client for a resource with explicit TLS configuration.
    /// The exact endpoint is required in standalone mode; there is no HTTPS-to-HTTP fallback.
    /// </summary>
    /// <param name="clientName">Unique name used with CreateClient.</param>
    /// <param name="resourceName">Aspire resource name.</param>
    /// <param name="handlerFactory">Factory for the primary HTTP message handler.</param>
    /// <param name="schemePreference">Service discovery scheme, normally HTTPS.</param>
    /// <param name="endpointName">Exact Aspire endpoint name.</param>
    /// <returns>This builder for chaining.</returns>
    public AspireIntegrationTestHostBuilder WithResourceClient(
        string clientName,
        string resourceName,
        Func<HttpMessageHandler> handlerFactory,
        string schemePreference = "https",
        string endpointName = "https")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientName);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemePreference);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointName);
        ArgumentNullException.ThrowIfNull(handlerFactory);
        if (_resources.Any(resource => string.Equals(resource.EffectiveClientName, clientName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("The HTTP client name is already registered.", nameof(clientName));
        }
        _resources.Add(new ResourceEndpoint(resourceName, schemePreference, endpointName)
        {
            ClientName = clientName,
            HandlerFactory = handlerFactory
        });
        return this;
    }

    /// <summary>
    /// Adds an activity source name to register with OpenTelemetry tracing so that
    /// test spans appear in the Aspire dashboard.
    /// </summary>
    /// <param name="name">The activity source name.</param>
    /// <returns>This builder for chaining.</returns>
    public AspireIntegrationTestHostBuilder WithActivitySource(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        _activitySourceNames.Add(name);
        return this;
    }

    /// <summary>
    /// Sets the factory that creates the <see cref="IDistributedApplicationTestingBuilder"/>
    /// for standalone mode. Required when running outside of an Aspire AppHost.
    /// </summary>
    /// <param name="factory">
    /// An async factory that creates and returns the testing builder.
    /// </param>
    /// <returns>This builder for chaining.</returns>
    public AspireIntegrationTestHostBuilder WithStandaloneBuilder(
        Func<Task<IDistributedApplicationTestingBuilder>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _createStandaloneBuilder = _ => factory();
        return this;
    }

    /// <summary>Supplies a cancellable standalone builder factory.</summary>
    public AspireIntegrationTestHostBuilder WithStandaloneBuilder(
        Func<CancellationToken, Task<IDistributedApplicationTestingBuilder>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _createStandaloneBuilder = factory;
        return this;
    }

    /// <summary>Overrides automatic execution mode selection.</summary>
    public AspireIntegrationTestHostBuilder WithExecutionMode(IntegrationTestExecutionMode mode)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));
        _executionMode = mode;
        return this;
    }

    /// <summary>Bounds standalone startup and readiness.</summary>
    public AspireIntegrationTestHostBuilder WithStartupTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        _startupTimeout = timeout;
        return this;
    }

    /// <summary>
    /// Configures the <see cref="IDistributedApplicationTestingBuilder"/> in standalone
    /// mode (e.g. adding projects, containers, or environment variables).
    /// </summary>
    /// <param name="configure">The configuration callback.</param>
    /// <returns>This builder for chaining.</returns>
    public AspireIntegrationTestHostBuilder ConfigureStandaloneBuilder(
        Action<IDistributedApplicationTestingBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _configureStandaloneBuilder = configure;
        return this;
    }

    /// <summary>
    /// Configures Aspire service defaults (service discovery, resilience, OpenTelemetry,
    /// etc.) on the lightweight host builder. Only invoked in AppHost mode; in standalone
    /// mode service discovery is unnecessary because HTTP clients receive direct endpoint
    /// URIs.
    /// </summary>
    /// <param name="configure">
    /// A callback that applies service defaults (e.g.
    /// <c>builder =&gt; builder.AddServiceDefaults()</c>).
    /// </param>
    /// <returns>This builder for chaining.</returns>
    public AspireIntegrationTestHostBuilder WithServiceDefaults(
        Action<IHostApplicationBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _configureServiceDefaults = configure;
        return this;
    }

    /// <summary>
    /// Builds the <see cref="AspireIntegrationTestHost"/>. In standalone mode this also
    /// creates and starts the <see cref="Aspire.Hosting.DistributedApplication"/>,
    /// waits for resources to reach the <c>Running</c> state, and resolves their endpoints.
    /// </summary>
    /// <returns>
    /// A configured but not yet started <see cref="AspireIntegrationTestHost"/>.
    /// Call <see cref="IHost.StartAsync(CancellationToken)"/> to start the host.
    /// </returns>
    public async Task<AspireIntegrationTestHost> BuildAsync(CancellationToken cancellationToken = default)
    {
        var options = new AspireIntegrationTestHostOptions
        {
            ExecutionMode = _executionMode,
            StartupTimeout = _startupTimeout,
            Resources = _resources.ToArray(),
            CreateStandaloneBuilder = _createStandaloneBuilder,
            ConfigureStandaloneBuilder = _configureStandaloneBuilder,
            ConfigureServiceDefaults = _configureServiceDefaults,
            ActivitySourceNames = _activitySourceNames.ToArray(),
        };

        var host = new AspireIntegrationTestHost(options);
        try
        {
            if (_resources.GroupBy(resource => resource.EffectiveClientName, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Count() > 1))
            {
                throw new ArgumentException("The HTTP client name is already registered.");
            }
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(options.StartupTimeout);
            await host.BuildInternalAsync(startup.Token);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }
}
