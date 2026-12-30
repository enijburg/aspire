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

    /// <summary>Defines a nonsecret named value.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithNamedValue(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string name, string value) =>
        resource.WithEnvironment("Gateway__NamedValues__" + ConfigurationName(name), value);

    /// <summary>Mounts a private named-value file; only its path enters resource configuration.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithSecretNamedValueFile(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string name, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/named-" + ConfigurationName(name),
            "NamedValueFiles__" + name);

    /// <summary>Registers a local JSON schema from a read-only mount for validate-content.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithPolicySchema(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string schemaId, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/schema-" + ConfigurationName(schemaId) + ".json",
            "PolicySchemaFiles__" + schemaId);

    /// <summary>Selects a registered default JSON schema for content rules without schema-id.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithDefaultPolicySchema(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string schemaId) =>
        resource.WithEnvironment("Gateway__DefaultPolicySchema", ConfigurationName(schemaId));

    /// <summary>Allows a secondary request destination and exposes it as a named value.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithPolicyEndpoint(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string name, EndpointReference endpoint) =>
        resource.WithEnvironment("Gateway__PolicyEndpoints__" + ConfigurationName(name), endpoint)
            .WithEnvironment("Gateway__NamedValues__" + name, endpoint);

    /// <summary>Allows an explicit secondary request destination and exposes it as a named value.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithPolicyEndpoint(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string name, string address) =>
        resource.WithEnvironment("Gateway__PolicyEndpoints__" + ConfigurationName(name), address)
            .WithEnvironment("Gateway__NamedValues__" + name, address);

    /// <summary>Explicitly opts in to plaintext secondary HTTP for local tests.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithInsecurePolicyHttp(
        this IResourceBuilder<ApiManagementSimulatorResource> resource) =>
        resource.WithEnvironment("Gateway__AllowInsecurePolicyHttp", "true");

    /// <summary>Configures custom CA validation for policy requests independently of the backend.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithPolicyRequestTrust(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/policy-ca.pem", "PolicyRequestCa");

    /// <summary>Configures a separate mutual TLS client credential for secondary policy requests.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithPolicyRequestClientCertificate(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string certificate, string key) =>
        GatewaySimulatorHosting.Mount(
            GatewaySimulatorHosting.Mount(resource, certificate, "/certificates/policy-client.pem", "PolicyRequestCertificate"),
            key, "/certificates/policy-client.key", "PolicyRequestKey");

    /// <summary>Configures synthetic API, operation, product and subscription metadata.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithPolicyMetadata(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string api, string operation,
        string product, string subscription) =>
        resource.WithEnvironment("Gateway__PolicyMetadata__Api", api)
            .WithEnvironment("Gateway__PolicyMetadata__Operation", operation)
            .WithEnvironment("Gateway__PolicyMetadata__Product", product)
            .WithEnvironment("Gateway__PolicyMetadata__Subscription", subscription);

    /// <summary>Enables local signed simulated managed identity tokens for explicitly allowed audiences.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithSimulatedManagedIdentity(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string signingKeyFile,
        string issuer, string subject, params string[] audiences)
    {
        ArgumentNullException.ThrowIfNull(audiences);
        if (audiences.Length == 0 || audiences.Any(value => string.IsNullOrWhiteSpace(value) || value.Contains(',')))
            throw new ArgumentException("Supply allowed development audiences.", nameof(audiences));
        return GatewaySimulatorHosting.Mount(resource, signingKeyFile, "/certificates/managed-identity.key",
                "ManagedIdentitySigningKeyFile")
            .WithEnvironment("Gateway__ManagedIdentityIssuer", issuer)
            .WithEnvironment("Gateway__ManagedIdentitySubject", subject)
            .WithEnvironment("Gateway__ManagedIdentityAudiences", string.Join(',', audiences));
    }

    private static string ConfigurationName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 64 || name.Contains("__", StringComparison.Ordinal) ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Invalid policy configuration name.", nameof(name));
        return name;
    }

    /// <summary>Registers a method/path operation, optionally with a local policy XML file.
    /// Once operations are registered, unmatched method/path combinations are rejected.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithOperationPolicy(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string operationId, string method,
        string pathTemplate, string? policyFile = null)
    {
        var id = ConfigurationName(operationId);
        var prefix = "PolicyOperations__" + id + "__";
        resource.WithEnvironment("Gateway__" + prefix + "Method", method)
            .WithEnvironment("Gateway__" + prefix + "Path", pathTemplate);
        return policyFile is null ? resource :
            GatewaySimulatorHosting.Mount(resource, policyFile, "/certificates/operation-" + id + ".xml", prefix + "PolicyFile");
    }

    /// <summary>Registers a named forwarding backend using the existing shared backend TLS settings.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithNamedBackend(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string backendId, EndpointReference endpoint) =>
        resource.WithEnvironment("Gateway__PolicyBackends__" + ConfigurationName(backendId), endpoint);

    /// <summary>Registers a named forwarding backend using an explicit local URL.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithNamedBackend(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string backendId, string address) =>
        resource.WithEnvironment("Gateway__PolicyBackends__" + ConfigurationName(backendId), address);

    /// <summary>Registers a read-only XML policy fragment.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithPolicyFragment(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string fragmentId, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/fragment-" + ConfigurationName(fragmentId) + ".xml",
            "PolicyFragments__" + fragmentId);

    /// <summary>Registers a synthetic product scope with a read-only policy file.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithProductPolicy(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string productId, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/product-" + ConfigurationName(productId) + ".xml",
            "PolicyProducts__" + productId);

    /// <summary>Registers an API with an explicit optional product, named backend and policy.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithApiPolicy(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string apiId, string pathPrefix,
        string? policyFile = null, string? backendId = null, string? productId = null)
    {
        var id = ConfigurationName(apiId);
        var prefix = "PolicyApis__" + id + "__";
        resource.WithEnvironment("Gateway__" + prefix + "PathPrefix", pathPrefix);
        if (backendId is not null) resource.WithEnvironment("Gateway__" + prefix + "BackendId", ConfigurationName(backendId));
        if (productId is not null) resource.WithEnvironment("Gateway__" + prefix + "ProductId", ConfigurationName(productId));
        return policyFile is null ? resource :
            GatewaySimulatorHosting.Mount(resource, policyFile, "/certificates/api-" + id + ".xml", prefix + "PolicyFile");
    }

    /// <summary>Registers an API-specific method/path operation; operation IDs are unique across the simulator.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithApiOperationPolicy(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string apiId, string operationId,
        string method, string pathTemplate, string? policyFile = null) =>
        resource.WithOperationPolicy(operationId, method, pathTemplate, policyFile)
            .WithEnvironment("Gateway__PolicyOperations__" + ConfigurationName(operationId) + "__ApiId", ConfigurationName(apiId));

    /// <summary>Loads a supported API policy XML file.</summary>
    public static IResourceBuilder<ApiManagementSimulatorResource> WithPolicyFile(
        this IResourceBuilder<ApiManagementSimulatorResource> resource, string path) =>
        GatewaySimulatorHosting.Mount(resource, path, "/certificates/policies.xml", "PolicyFile");
}
