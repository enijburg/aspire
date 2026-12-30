using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.GatewaySimulators;

namespace Aspire.Hosting.ApplicationGatewaySimulator;

/// <summary>Registers and configures the application gateway test simulator.</summary>
public static class ApplicationGatewaySimulatorExtensions
{
    /// <summary>Adds the independently runnable simulator; optionally builds the container from a repository checkout.</summary>
    /// <param name="builder">Distributed application builder.</param>
    /// <param name="name">Unique resource name.</param>
    /// <param name="dockerBuildContext">Optional repository root containing the runtime Dockerfile; otherwise uses the locally available image.</param>
    /// <returns>Typed resource builder.</returns>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> AddApplicationGatewaySimulator(
        this IDistributedApplicationBuilder builder, string name, string? dockerBuildContext = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.ExecutionContext.IsPublishMode)
        {
            throw new InvalidOperationException("The gateway simulator is for local run and test mode only.");
        }
        return GatewaySimulatorHosting.Configure(builder.AddResource(new ApplicationGatewaySimulatorResource(name)),
            "aspire-application-gateway-simulator", "src/Aspire.ApplicationGatewaySimulator/Dockerfile", dockerBuildContext);
    }

    /// <summary>Configures an Aspire endpoint as the backend destination.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithBackend(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, EndpointReference backend) =>
        resource.WithEnvironment("Gateway__BackendAddress", backend);

    /// <summary>Configures an explicit absolute backend URL.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithBackend(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string address) =>
        GatewaySimulatorHosting.Backend(resource, address);

    /// <summary>Explicitly opts in to a plaintext HTTP backend in local tests.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithInsecureHttpBackend(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource) =>
        resource.WithEnvironment("Gateway__AllowInsecureHttpBackend", "true");

    /// <summary>Configures the HTTPS server certificate and private key as read-only file mounts.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithServerCertificate(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string certificate, string privateKey) =>
        GatewaySimulatorHosting.Mount(
            GatewaySimulatorHosting.Mount(resource, certificate, "/certificates/server.pem", "ServerCertificate"),
            privateKey, "/certificates/server.key", "ServerKey");

    /// <summary>Requires a TLS client certificate.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithMutualTls(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource) =>
        resource.WithEnvironment("Gateway__RequireClientCertificate", "true");

    /// <summary>Configures the explicit trusted CA bundle for inbound TLS clients.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithTrustedClientCa(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/client-ca.pem", "TrustedClientCa");

    /// <summary>Requires an exact trusted client certificate in addition to CA validation.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithTrustedClientCertificate(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/trusted-client.pem", "TrustedClientCertificate");

    /// <summary>Configures a custom trust bundle for the HTTPS backend, retaining hostname verification.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithBackendTrust(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/backend-ca.pem", "BackendCa");

    /// <summary>Configures the gateway's own certificate and private key for outgoing mutual TLS.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithBackendClientCertificate(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string certificate, string privateKey) =>
        GatewaySimulatorHosting.Mount(
            GatewaySimulatorHosting.Mount(resource, certificate, "/certificates/backend-client.pem", "BackendClientCertificate"),
            privateKey, "/certificates/backend-client.key", "BackendClientKey");

    /// <summary>Matches requests under the supplied path prefix.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithRoutePrefix(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string prefix) =>
        resource.WithEnvironment("Gateway__RoutePrefix", prefix);

    /// <summary>Configures YARP's backend activity timeout in seconds.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithBackendTimeout(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, int seconds) =>
        resource.WithEnvironment("Gateway__BackendTimeoutSeconds", seconds.ToString(CultureInfo.InvariantCulture));

    /// <summary>Marks only the HTTPS data-plane endpoint as external, not the health listener.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithExternalHttpsEndpoint(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource) =>
        resource.WithEndpoint("https", endpoint => endpoint.IsExternal = true);

    /// <summary>Extracts a synthetic key from the authenticated certificate and replaces the named inbound header.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithSyntheticKeyHeader(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource, string headerName = "X-Synthetic-Key") =>
        resource.WithEnvironment("Gateway__SyntheticKeyHeader", headerName);
}
