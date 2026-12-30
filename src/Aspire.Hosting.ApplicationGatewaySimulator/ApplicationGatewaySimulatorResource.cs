using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.ApplicationGatewaySimulator;

/// <summary>Represents a development-only application gateway simulator container.</summary>
/// <param name="name">Aspire resource name.</param>
public sealed class ApplicationGatewaySimulatorResource(string name) : ContainerResource(name), IResourceWithServiceDiscovery
{
}
