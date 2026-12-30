using System.Diagnostics.Metrics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Threading.Channels;
using Aspire.GatewaySimulators;
using Microsoft.IdentityModel.Tokens;

namespace Aspire.ApiManagementSimulator;

internal sealed record PolicyHttpResponse(int StatusCode, PolicyBody Body);
internal sealed record PolicyHttpRequest(Uri Url, string Method, Dictionary<string, string[]> Headers, byte[]? Body, int Timeout);

internal sealed class PolicyServices : IAsyncDisposable
{
    private static readonly Meter Meter = new(PolicyPipeline.TelemetryName);
    private static readonly Counter<long> Deliveries = Meter.CreateCounter<long>("apim.policy.one-way.deliveries");
    private readonly GatewayTls _tls = new();
    private readonly HttpClient _client;
    private readonly Uri[] _destinations;
    private readonly Channel<PolicyHttpRequest> _queue = Channel.CreateBounded<PolicyHttpRequest>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly SimulatedManagedIdentity? _identity;
    private readonly bool _allowHttp;

    internal PolicyServices(GatewayOptions options, TimeProvider clock)
    {
        _allowHttp = options.AllowInsecurePolicyHttp;
        _destinations = options.PolicyEndpoints.Values.Select(value => ParseDestination(value, _allowHttp)).ToArray();
        if (_destinations.Any(uri => uri.Scheme == "http") &&
            (!string.IsNullOrEmpty(options.PolicyRequestCa) || !string.IsNullOrEmpty(options.PolicyRequestCertificate)
                || !string.IsNullOrEmpty(options.PolicyRequestKey)))
            throw new InvalidOperationException("Plaintext policy destinations cannot share TLS credentials.");
        _identity = SimulatedManagedIdentity.Create(options, clock);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxConnectionsPerServer = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        try
        {
            _tls.CreateBackendConfiguration(new GatewayOptions
            {
                BackendCa = options.PolicyRequestCa,
                BackendClientCertificate = options.PolicyRequestCertificate,
                BackendClientKey = options.PolicyRequestKey
            })(handler);
            _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }
        catch
        {
            handler.Dispose();
            _tls.Dispose();
            throw;
        }
        _worker = WorkAsync();
    }

    internal bool HasIdentity => _identity is not null;
    internal bool HasDestinations => _destinations.Length != 0;
    internal string GetToken(string audience) => (_identity ??
        throw new InvalidOperationException("Simulated managed identity is not configured.")).GetToken(audience);

    private static Uri ParseDestination(string value, bool allowHttp)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" &&
            (uri.Scheme != "http" || !allowHttp) || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.Query))
            throw new InvalidOperationException("Invalid configured policy endpoint.");
        return uri;
    }

    internal Uri Authorize(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" && (uri.Scheme != "http" || !_allowHttp) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment) ||
            !_destinations.Any(destination => destination.Scheme == uri.Scheme &&
                string.Equals(destination.IdnHost, uri.IdnHost, StringComparison.OrdinalIgnoreCase) &&
                destination.Port == uri.Port && InPath(destination.AbsolutePath, uri.AbsolutePath)))
            throw new InvalidOperationException("Policy request destination is not allowed.");
        // Prevent encoded path traversal and ambiguous encoded path separators.
        if (uri.AbsolutePath.Contains("%", StringComparison.Ordinal) ||
            uri.AbsolutePath.Contains('\\') || uri.AbsolutePath.Contains("//", StringComparison.Ordinal))
            throw new InvalidOperationException("Ambiguous policy request path.");
        return uri;
    }

    private static bool InPath(string root, string path)
    {
        var prefix = root.TrimEnd('/');
        return prefix.Length == 0 || path.Equals(prefix, StringComparison.Ordinal) ||
            path.StartsWith(prefix + "/", StringComparison.Ordinal);
    }

    internal async Task<PolicyHttpResponse> SendAsync(PolicyHttpRequest request, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(request.Timeout));
        using var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Url);
        if (request.Body is not null) message.Content = new ByteArrayContent(request.Body);
        foreach (var (name, values) in request.Headers)
        {
            if (message.Headers.TryAddWithoutValidation(name, values)) continue;
            message.Content ??= new ByteArrayContent([]);
            if (!message.Content.Headers.TryAddWithoutValidation(name, values))
                throw new InvalidOperationException("Unsupported policy request header.");
        }
        using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
        var body = await PolicyBody.ReadAsync(stream, limit.Token);
        return new PolicyHttpResponse((int)response.StatusCode, new PolicyBody(body));
    }

    internal void Enqueue(PolicyHttpRequest request)
    {
        // Immutable snapshot. Never capture HttpContext or unbounded background tasks.
        if (!_queue.Writer.TryWrite(request))
            throw new InvalidOperationException("Policy one-way request queue is full.");
    }

    private async Task WorkAsync()
    {
        try
        {
            await foreach (var request in _queue.Reader.ReadAllAsync(_stop.Token))
            {
                var outcome = "error";
                try
                {
                    var response = await SendAsync(request, _stop.Token);
                    outcome = response.StatusCode is >= 200 and < 300 ? "delivered" : "rejected";
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or
                    IOException or InvalidOperationException)
                {
                    // Record only bounded outcome, never the destination, body or credentials.
                }
                finally
                {
                    Deliveries.Add(1, new KeyValuePair<string, object?>("apim.policy.outcome", outcome));
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _stop.CancelAfter(TimeSpan.FromSeconds(5));
        try { await _worker; }
        finally
        {
            _client.Dispose();
            _tls.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class SimulatedManagedIdentity(
        string issuer, string subject, HashSet<string> audiences, SymmetricSecurityKey key, TimeProvider clock)
    {
        internal static SimulatedManagedIdentity? Create(GatewayOptions options, TimeProvider clock)
        {
            if (options.ManagedIdentitySigningKeyFile is null && options.ManagedIdentityIssuer is null &&
                options.ManagedIdentitySubject is null && options.ManagedIdentityAudiences is null) return null;
            if (string.IsNullOrWhiteSpace(options.ManagedIdentityIssuer) || string.IsNullOrWhiteSpace(options.ManagedIdentitySubject) ||
                string.IsNullOrWhiteSpace(options.ManagedIdentityAudiences) || string.IsNullOrEmpty(options.ManagedIdentitySigningKeyFile) ||
                !File.Exists(options.ManagedIdentitySigningKeyFile) || new FileInfo(options.ManagedIdentitySigningKeyFile).Length > 8192)
                throw new InvalidOperationException("Incomplete simulated managed identity configuration.");
            var bytes = Convert.FromBase64String(File.ReadAllText(options.ManagedIdentitySigningKeyFile).Trim());
            if (bytes.Length < 32) throw new InvalidOperationException("Invalid simulated managed identity signing key.");
            return new SimulatedManagedIdentity(options.ManagedIdentityIssuer, options.ManagedIdentitySubject,
                options.ManagedIdentityAudiences.Split(',').ToHashSet(StringComparer.Ordinal),
                new SymmetricSecurityKey(bytes), clock);
        }

        internal string GetToken(string audience)
        {
            if (!audiences.Contains(audience))
                throw new InvalidOperationException("Simulated managed identity audience is not allowed.");
            var now = clock.GetUtcNow().UtcDateTime;
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience,
                [new Claim("sub", subject), new Claim("jti", Guid.NewGuid().ToString("N"))],
                now, now.AddMinutes(5), new SigningCredentials(key, SecurityAlgorithms.HmacSha256)));
        }
    }
}
