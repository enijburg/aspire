using System.Reflection;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.GatewaySimulators;

internal static class GatewaySimulatorHosting
{
    internal static IResourceBuilder<T> Configure<T>(IResourceBuilder<T> resource,
        string image, string dockerfilePath, string? dockerBuildContext)
        where T : ContainerResource
    {
        var version = typeof(GatewaySimulatorHosting).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "GatewaySimulatorImageTag").Value!;
        resource.WithImage(image, version)
            .WithHttpsEndpoint(targetPort: 8443, name: "https", isProxied: false)
            .WithHttpEndpoint(targetPort: 8080, name: "health")
            .WithHttpHealthCheck("/health", endpointName: "health")
            .WithOtlpExporter();

        if (dockerBuildContext is not null)
        {
            resource.WithDockerfile(
                Path.GetFullPath(dockerBuildContext, resource.ApplicationBuilder.AppHostDirectory),
                dockerfilePath);
        }
        else
        {
            resource.WithImagePullPolicy(ImagePullPolicy.Never);
        }
        return resource;
    }

    internal static IResourceBuilder<T> Mount<T>(IResourceBuilder<T> resource, string path,
        string target, string setting)
        where T : ContainerResource
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path, resource.ApplicationBuilder.AppHostDirectory);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Required simulator configuration file was not found.", fullPath);
        }
        return resource.WithBindMount(fullPath, target, isReadOnly: true)
            .WithEnvironment("Gateway__" + setting, target);
    }

    internal static IResourceBuilder<T> Backend<T>(IResourceBuilder<T> resource, string address)
        where T : ContainerResource
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        return resource.WithEnvironment("Gateway__BackendAddress", address);
    }
}
