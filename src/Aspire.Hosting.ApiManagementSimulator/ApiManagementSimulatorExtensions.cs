using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.GatewaySimulators;

namespace Aspire.Hosting.ApiManagementSimulator;

/// <summary>Registers and configures the API management test simulator.</summary>
public static class ApiManagementSimulatorExtensions
{
    /// <summary>Adds the independently runnable simulator; optionally builds the container from a repository checkout.</summary>
    /// <param name="builder">Distributed application builder.</param>
    /// <param name="name">Unique resource name.</param>
    /// <param name="dockerBuildContext">Optional repository root containing the runtime Dockerfile; otherwise uses the locally available image.</param>
    /// <returns>Typed resource builder.</returns>
    public static IResourceBuilder<ApiManagementSimulatorResource> AddApiManagementSimulator(
        this IDistributedApplicationBuilder builder, string name, string? dockerBuildContext = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.ExecutionContext.IsPublishMode)
        {
            throw new InvalidOperationException("The gateway simulator is for local run and test mode only.");
        }
        return GatewaySimulatorHosting.Configure(builder.AddResource(new ApiManagementSimulatorResource(name)),
            "aspire-api-management-simulator", "src/Aspire.ApiManagementSimulator/Dockerfile", dockerBuildContext);
    }

    /// <summary>Configures an Aspire endpoint as the backend destination.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithBackend(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, EndpointReference backend) =>
        resource.WithEnvironment("Gateway__BackendAddress", backend);

    /// <summary>Configures an explicit absolute backend URL.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithBackend(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string address) =>
        GatewaySimulatorHosting.Backend(resource, address);

    /// <summary>Explicitly opts in to a plaintext HTTP backend in local tests.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithInsecureHttpBackend(
        this IResourceBuilder<ApiManagementSimulatorResource> resource) =>
        resource.WithEnvironment("Gateway__AllowInsecureHttpBackend", "true");

    /// <summary>Configures the HTTPS server certificate and private key as read-only file mounts.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithServerCertificate(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string certificate, string privateKey) =>
        GatewaySimulatorHosting.Mount(
            GatewaySimulatorHosting.Mount(resource, certificate, "/certificates/server.pem", "ServerCertificate"),
            privateKey, "/certificates/server.key", "ServerKey");

    /// <summary>Requires a TLS client certificate.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithMutualTls(
        this IResourceBuilder<ApiManagementSimulatorResource> resource) =>
        resource.WithEnvironment("Gateway__RequireClientCertificate", "true");

    /// <summary>Configures the explicit trusted CA bundle for inbound TLS clients.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithTrustedClientCa(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/client-ca.pem", "TrustedClientCa");

    /// <summary>Requires an exact trusted client certificate in addition to CA validation.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithTrustedClientCertificate(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/trusted-client.pem", "TrustedClientCertificate");

    /// <summary>Configures a custom trust bundle for the HTTPS backend, retaining hostname verification.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithBackendTrust(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/backend-ca.pem", "BackendCa");

    /// <summary>Configures the gateway's own certificate and private key for outgoing mutual TLS.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithBackendClientCertificate(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string certificate, string privateKey) =>
        GatewaySimulatorHosting.Mount(
            GatewaySimulatorHosting.Mount(resource, certificate, "/certificates/backend-client.pem", "BackendClientCertificate"),
            privateKey, "/certificates/backend-client.key", "BackendClientKey");

    /// <summary>Matches requests under the supplied path prefix.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithRoutePrefix(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string prefix) =>
        resource.WithEnvironment("Gateway__RoutePrefix", prefix);

    /// <summary>Configures YARP's backend activity timeout in seconds.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithBackendTimeout(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, int seconds) =>
        resource.WithEnvironment("Gateway__BackendTimeoutSeconds", seconds.ToString(CultureInfo.InvariantCulture));

    /// <summary>Marks only the HTTPS data-plane endpoint as external, not the health listener.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithExternalHttpsEndpoint(
        this IResourceBuilder<ApiManagementSimulatorResource> resource) =>
        resource.WithEndpoint("https", endpoint => endpoint.IsExternal = true);

    /// <summary>Requires a single valid synthetic key from an explicitly trusted TLS peer.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithRequiredSyntheticKey(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string headerName = "X-Synthetic-Key") =>
        resource.WithEnvironment("Gateway__SyntheticKeyHeader", headerName);

    /// <summary>Restricts the accepted synthetic keys to the supplied case-sensitive allowlist.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithAllowedSyntheticKeys(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Length == 0 || keys.Any(key => string.IsNullOrWhiteSpace(key) || key.Contains(',')))
        {
            throw new ArgumentException("Supply at least one valid synthetic key.", nameof(keys));
        }
        return resource.WithEnvironment("Gateway__AllowedSyntheticKeys", string.Join(',', keys));
    }

    /// <summary>Mounts an owner-protected Base64 signing key file for the explicit dev-jwt-signing-key policy named value.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithJwtSigningKeyFile(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/jwt-signing.key", "JwtSigningKeyFile");

    /// <summary>Loads a supported inbound API policy XML file.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithPolicyFile(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/policies.xml", "PolicyFile");
}
