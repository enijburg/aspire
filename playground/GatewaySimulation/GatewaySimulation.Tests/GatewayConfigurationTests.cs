using System.Net;
using System.Security.Authentication;
using Aspire.ApiManagementSimulator;
using Aspire.GatewaySimulators;
using Aspire.Testing.MSTest;
using Microsoft.Extensions.Configuration;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class GatewayConfigurationTests
{
    [TestMethod]
    public void HttpBackend_RequiresExplicitOptIn()
    {
        var options = new ApimGatewayOptions { BackendAddress = "http://backend:8080" };
        Assert.ThrowsExactly<InvalidOperationException>(() => ApimConfigurationValidation.Validate(options));
        options.AllowInsecureHttpBackend = true;
        ApimConfigurationValidation.Validate(options);
        options.BackendCa = "ca.pem";
        Assert.ThrowsExactly<InvalidOperationException>(() => ApimConfigurationValidation.Validate(options));
    }

    [TestMethod]
    public void HttpsBackend_IsAcceptedByDefault() =>
        ApimConfigurationValidation.Validate(new ApimGatewayOptions { BackendAddress = "https://backend:8443" });

    [TestMethod]
    public void ApimOptions_BindListenerAndPolicyConfigurationFromSameSection()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gateway:ServerCertificate"] = "synthetic.pem",
            ["Gateway:RequireClientCertificate"] = "true",
            ["Gateway:BackendAddress"] = "https://synthetic.invalid",
            ["Gateway:PolicyOperations:synthetic-operation:Method"] = "GET",
            ["Gateway:PolicyOperations:synthetic-operation:Path"] = "/synthetic"
        }).Build();

        var options = config.GetSection("Gateway").Get<ApimGatewayOptions>()!;
        Assert.AreEqual("synthetic.pem", options.ServerCertificate);
        Assert.IsTrue(options.RequireClientCertificate);
        Assert.AreEqual("https://synthetic.invalid", options.BackendAddress);
        Assert.AreEqual("/synthetic", options.PolicyOperations["synthetic-operation"].Path);

        var listener = config.GetSection("Gateway").Get<GatewayListenerOptions>()!;
        Assert.AreEqual(options.ServerCertificate, listener.ServerCertificate);
        Assert.IsTrue(listener.RequireClientCertificate);
    }

    [TestMethod]
    public void SharedTransport_IsolatedAndUsesModernTls()
    {
        using var tls = new GatewayTls();
        using var handler = tls.CreateTransport(null, null, null, TimeSpan.FromSeconds(7));
        Assert.IsFalse(handler.UseCookies);
        Assert.IsFalse(handler.UseProxy);
        Assert.IsFalse(handler.AllowAutoRedirect);
        Assert.AreEqual(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.AreEqual(SslProtocols.Tls12 | SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
        Assert.AreEqual(TimeSpan.FromSeconds(7), handler.ConnectTimeout);
        Assert.IsNull(handler.SslOptions.RemoteCertificateValidationCallback);
    }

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
