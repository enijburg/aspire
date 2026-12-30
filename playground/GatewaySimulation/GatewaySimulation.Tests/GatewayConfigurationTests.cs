using Aspire.GatewaySimulators;
using Aspire.Testing.MSTest;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class GatewayConfigurationTests
{
    [TestMethod]
    public void HttpBackend_RequiresExplicitOptIn()
    {
        var options = new GatewayOptions { BackendAddress = "http://backend:8080" };
        Assert.ThrowsExactly<InvalidOperationException>(() => GatewayRuntime.Validate(options));
        options.AllowInsecureHttpBackend = true;
        GatewayRuntime.Validate(options);
        options.BackendCa = "ca.pem";
        Assert.ThrowsExactly<InvalidOperationException>(() => GatewayRuntime.Validate(options));
    }

    [TestMethod]
    public void HttpsBackend_IsAcceptedByDefault() =>
        GatewayRuntime.Validate(new GatewayOptions { BackendAddress = "https://backend:8443" });

    [TestMethod]
    public async Task AppHostMode_DoesNotInvokeStandaloneFactory()
    {
        await using var host = await AspireIntegrationTestHost.CreateBuilder()
            .WithExecutionMode(IntegrationTestExecutionMode.AppHost)
            .WithStandaloneBuilder(_ => throw new InvalidOperationException("Unexpected standalone factory."))
            .BuildAsync();
        Assert.IsFalse(host.IsStandalone);
    }

    [TestMethod]
    public async Task StandaloneMode_RequiresFactory()
    {
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            AspireIntegrationTestHost.CreateBuilder()
                .WithExecutionMode(IntegrationTestExecutionMode.Standalone).BuildAsync());
    }

    [TestMethod]
    public async Task StandaloneStartup_ObservesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            AspireIntegrationTestHost.CreateBuilder()
                .WithExecutionMode(IntegrationTestExecutionMode.Standalone).BuildAsync(cts.Token));
    }
}
