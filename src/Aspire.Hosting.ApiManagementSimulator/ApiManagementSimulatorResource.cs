using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.ApiManagementSimulator;

/// <summary>Represents a development-only API management simulator container.</summary>
/// <param name="name">Aspire resource name.</param>
public sealed class ApiManagementSimulatorResource(string name) : ContainerResource(name), IResourceWithServiceDiscovery
{
}
