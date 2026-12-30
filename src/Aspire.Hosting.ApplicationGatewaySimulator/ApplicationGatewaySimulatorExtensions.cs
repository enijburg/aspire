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

    /// <summary>Marks only the HTTPS data-plane endpoint as external, not the health listener.</summary>
    public static IResourceBuilder<ApplicationGatewaySimulatorResource> WithExternalHttpsEndpoint(
        this IResourceBuilder<ApplicationGatewaySimulatorResource> resource) =>
        resource.WithEndpoint("https", endpoint => endpoint.IsExternal = true);

}
