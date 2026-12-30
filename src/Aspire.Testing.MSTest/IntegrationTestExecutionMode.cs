namespace Aspire.Testing.MSTest;

/// <summary>Specifies who owns the integration test application's lifecycle.</summary>
public enum IntegrationTestExecutionMode
{
    /// <summary>Use the explicit AppHost environment marker, otherwise standalone.</summary>
    Auto,
    /// <summary>Connect to resources started by an existing AppHost.</summary>
    AppHost,
    /// <summary>Start and own a distributed application.</summary>
    Standalone
}
