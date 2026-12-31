using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.GatewaySimulators;

namespace Aspire.ApplicationGatewaySimulator.Features.BackendSettings;

internal static class BackendTransport
{
    internal static SocketsHttpHandler Create(GatewayTls tls, BackendSettingsOptions settings, string? sni)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(settings.TimeoutSeconds)
        };
        handler.SslOptions.EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
        tls.CreateBackendConfiguration(settings.TrustedCa, settings.SimulatorClientCertificate,
            settings.SimulatorClientKey)(handler);
        if (sni is not null)
        {
            // The HTTP Host header and TLS SNI are independently configurable. An
            // authenticated stream prevents SocketsHttpHandler re-selecting SNI from Host.
            handler.ConnectCallback = async (context, cancellationToken) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
                    var stream = new SslStream(new NetworkStream(socket, ownsSocket: true));
                    try
                    {
                        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                        {
                            TargetHost = sni,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            ApplicationProtocols = [SslApplicationProtocol.Http11],
                            RemoteCertificateValidationCallback = handler.SslOptions.RemoteCertificateValidationCallback,
                            ClientCertificates = handler.SslOptions.ClientCertificates
                        }, cancellationToken);
                        return stream;
                    }
                    catch
                    {
                        await stream.DisposeAsync();
                        throw;
                    }
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return handler;
    }

    internal static string SelectHost(BackendSettingsOptions settings, Uri destination, string originalHost) =>
        settings.HostSelection switch
        {
            HostSelection.Override => settings.HostName!,
            HostSelection.BackendAddress => destination.Host,
            _ => originalHost
        };

    internal static string OverridePath(string path, string? matchedPattern, string? pathOverride)
    {
        if (pathOverride is null) return path;
        var suffix = matchedPattern is null ? path :
            matchedPattern.EndsWith('*') && path.StartsWith(matchedPattern[..^1], StringComparison.OrdinalIgnoreCase) ?
                path[matchedPattern[..^1].Length..] :
                path.Equals(matchedPattern, StringComparison.OrdinalIgnoreCase) ? "" : path;
        return pathOverride.TrimEnd('/') + "/" + suffix.TrimStart('/');
    }
}

internal sealed class ResponseDeadlineHandler(HttpMessageHandler inner, TimeSpan timeout) : DelegatingHandler(inner)
{
    internal static readonly HttpRequestOptionsKey<DeadlineState> StateKey = new("appgw.responseDeadline");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return await base.SendAsync(request, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            if (request.Options.TryGetValue(StateKey, out var state)) state.Expired = true;
            throw;
        }
    }
}

internal sealed class DeadlineState
{
    internal bool Expired { get; set; }
}
