using Aspire.GatewaySimulators;

namespace Aspire.ApiManagementSimulator;

internal static class ApimConfigurationValidation
{
    internal static void Validate(ApimGatewayOptions options)
    {
        ValidateBackendAddress(options, options.BackendAddress);
        foreach (var address in options.PolicyBackends.Values) ValidateBackendAddress(options, address);
        if (options.BackendTimeoutSeconds is < 1 or > 600 ||
            !options.RoutePrefix.StartsWith('/') || options.RoutePrefix.Contains('{') ||
            options.RoutePrefix.Contains('}') || options.RoutePrefix.Contains('?'))
        {
            throw new InvalidOperationException("Invalid route prefix or backend timeout.");
        }
        if (options.SyntheticKeyHeader is not null &&
            (!SyntheticKey.IsHeaderName(options.SyntheticKeyHeader) ||
             !options.SyntheticKeyHeader.StartsWith("X-", StringComparison.OrdinalIgnoreCase) ||
             options.SyntheticKeyHeader.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Synthetic key header must be a dedicated X- header.");
        }
    }
    private static void ValidateBackendAddress(ApimGatewayOptions options, string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var backend) ||
            (backend.Scheme != "https" && backend.Scheme != "http") ||
            !string.IsNullOrEmpty(backend.UserInfo) || !string.IsNullOrEmpty(backend.Fragment) ||
            !string.IsNullOrEmpty(backend.Query))
        {
            throw new InvalidOperationException("A valid absolute HTTP(S) backend address is required.");
        }
        if (backend.Scheme == "http" && !options.AllowInsecureHttpBackend)
        {
            throw new InvalidOperationException("Plaintext HTTP backends require explicit local-test opt-in.");
        }
        if (backend.Scheme != "https" &&
            (!string.IsNullOrWhiteSpace(options.BackendCa) ||
             !string.IsNullOrWhiteSpace(options.BackendClientCertificate) ||
             !string.IsNullOrWhiteSpace(options.BackendClientKey)))
        {
            throw new InvalidOperationException("Backend TLS options require an HTTPS backend.");
        }
    }
}
