using System.Net;
using System.Security.Cryptography;
using Aspire.ApplicationGatewaySimulator.Features.ConnectionDraining;
using Aspire.ApplicationGatewaySimulator.Features.SessionAffinity;
using Aspire.ApplicationGatewaySimulator.Features.BackendSettings;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.HealthProbes;
using Aspire.ApplicationGatewaySimulator.Features.Routing;
using Aspire.GatewaySimulators;

namespace Aspire.ApplicationGatewaySimulator.Features.BackendPools;

internal sealed class BackendPoolRegistry : BackgroundService
{
    private readonly Dictionary<(string Pool, string Settings), Pool> _pools = new();
    private readonly GatewayTls _tls = new();
    private readonly GatewayConfiguration _configuration;
    private readonly ILogger _logger;
    private bool _disposed;

    internal BackendPoolRegistry(GatewayConfiguration configuration, ILogger logger)
    {
        _configuration = configuration;
        _logger = logger;
        try
        {
            foreach (var rule in configuration.RoutingRules.Values)
            {
                if (rule.Pool is not null) Register(rule.Pool, rule.Settings!);
                foreach (var path in rule.Paths)
                    if (path.Pool is not null) Register(path.Pool, path.Settings!);
            }
            if (configuration.MembershipFile is { } file)
                ApplyMembership(MembershipSnapshot.Load(file, configuration));
        }
        catch
        {
            Dispose();
            throw;
        }

        void Register(string poolName, string settingsName)
        {
            var key = Key(poolName, settingsName);
            if (_pools.ContainsKey(key)) return;
            var settings = configuration.BackendSettings[settingsName];
            var probe = settings.Probe is null ? new ProbeOptions() : configuration.HealthProbes[settings.Probe];
            var pool = new Pool(poolName, settingsName, settings);
            _pools.Add(key, pool);
            foreach (var (name, address) in configuration.BackendPools[poolName].Destinations)
            {
                var uri = ConfigurationValidation.ParseDestination(address);
                var transport = BackendTransport.Create(_tls, settings, settings.SniName);
                var invoker = new HttpMessageInvoker(new ResponseDeadlineHandler(transport,
                    TimeSpan.FromSeconds(settings.TimeoutSeconds)));
                var probeUri = new UriBuilder(uri)
                {
                    Scheme = probe.Protocol ?? uri.Scheme,
                    Port = probe.Port ?? uri.Port,
                    Path = probe.Path
                }.Uri;
                var probeHost = probe.Host ?? BackendTransport.SelectHost(settings, uri, "127.0.0.1");
                var probeClient = new HttpClient(BackendTransport.Create(_tls, settings, null))
                {
                    Timeout = TimeSpan.FromSeconds(probe.TimeoutSeconds)
                };
                pool.Members.Add(new Member(name, uri, invoker, probeClient, probeUri, probeHost, probe, settings.ConnectionDrainingSeconds, logger));
            }
        }
    }

    internal Pool Get(Target target) => _pools[Key(target.Pool!, target.Settings!)];

    private static (string, string) Key(string pool, string settings) =>
        (pool.ToUpperInvariant(), settings.ToUpperInvariant());

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tasks = _pools.Values.SelectMany(pool => pool.Members)
            .Select(member => member.RunProbeAsync(stoppingToken)).ToList();
        if (_configuration.MembershipFile is { } file)
            tasks.Add(MonitorMembershipAsync(file, stoppingToken));
        return Task.WhenAll(tasks);
    }

    private async Task MonitorMembershipAsync(string path, CancellationToken stoppingToken)
    {
        var invalid = false;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (!await timer.WaitForNextTickAsync(stoppingToken)) break; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            try
            {
                ApplyMembership(MembershipSnapshot.Load(path, _configuration));
                invalid = false;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                InvalidOperationException or System.Text.Json.JsonException)
            {
                // A partially written or invalid snapshot must not alter known-good state.
                if (!invalid) _logger.LogWarning("Application Gateway ignored an invalid membership snapshot.");
                invalid = true;
            }
        }
    }

    private void ApplyMembership(MembershipSnapshot snapshot)
    {
        foreach (var pool in _pools.Values)
            foreach (var member in pool.Members)
            {
                var registered = snapshot.IsRegistered(pool.Name, member.Name);
                if (member.Lifecycle.SetRegistered(registered))
                    _logger.LogInformation("Application Gateway pool {Pool} member {Member} registered: {Registered}",
                        pool.Name, member.Name, registered);
            }
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        base.Dispose();
        foreach (var member in _pools.Values.SelectMany(pool => pool.Members)) member.Dispose();
        _tls.Dispose();
    }

    internal sealed class Pool(string name, string settingsName, BackendSettingsOptions settings)
    {
        private int _position = -1;
        private readonly AffinityCookies? _affinity = settings.CookieBasedAffinity ?
            new(name, settingsName, settings.AffinityCookieName, RandomNumberGenerator.GetBytes(32)) : null;
        internal string Name { get; } = name;
        internal BackendSettingsOptions Settings { get; } = settings;
        internal List<Member> Members { get; } = [];

        internal Selection? Choose(HttpContext context)
        {
            if (_affinity is { } affinity && affinity.Read(context.Request) is { } token)
            {
                var sticky = Members.FirstOrDefault(member => affinity.Token(member.Name).Equals(token, StringComparison.Ordinal));
                if (sticky is not null && sticky.Health.Healthy && sticky.Lifecycle.Acquire(sticky: true) is { } lease)
                    return new(sticky, lease, affinity, token);
            }
            if (Members.Count == 0) return null;
            var index = (uint)Interlocked.Increment(ref _position) % (uint)Members.Count;
            for (var offset = 0; offset < Members.Count; offset++)
            {
                var member = Members[(int)((index + (uint)offset) % (uint)Members.Count)];
                if (member.Health.Healthy && member.Lifecycle.Acquire(sticky: false) is { } lease)
                    return new(member, lease, _affinity, _affinity?.Token(member.Name));
            }
            return null;
        }
    }

    internal sealed record Selection(Member Member, MemberLifecycle.Lease Lease, AffinityCookies? Affinity, string? Token) : IDisposable
    {
        public void Dispose() => Lease.Dispose();
        internal void ScheduleCookie(HttpContext context)
        {
            if (Affinity is not null && Token is not null) Affinity.Write(context, Token);
        }
    }

    internal sealed class Member(string name, Uri address, HttpMessageInvoker client, HttpClient probeClient,
        Uri probeUri, string probeHost, ProbeOptions probe, int drainingSeconds, ILogger logger) : IDisposable
    {
        private readonly (int min, int max)[] _accepted = ProbeHealth.ParseStatusCodes(probe.StatusCodes);
        internal string Name { get; } = name;
        internal MemberLifecycle Lifecycle { get; } = new(drainingSeconds);
        internal Uri Address { get; } = address;
        internal HttpMessageInvoker Client { get; } = client;
        internal ProbeHealth Health { get; } = new(probe.UnhealthyThreshold);

        internal async Task RunProbeAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var success = false;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(probe.TimeoutSeconds));
                    using var request = new HttpRequestMessage(HttpMethod.Get, probeUri)
                    {
                        Version = HttpVersion.Version11,
                        VersionPolicy = HttpVersionPolicy.RequestVersionExact
                    };
                    request.Headers.Host = probeHost;
                    using var response = await probeClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    success = _accepted.Any(range => (int)response.StatusCode >= range.min && (int)response.StatusCode <= range.max);
                    if (success && probe.BodyContains is { } expected)
                    {
                        // Limit probe body inspection to 64 KiB of text; no unbounded buffering.
                        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
                        var buffer = new char[65536];
                        var count = await reader.ReadBlockAsync(buffer.AsMemory(), timeout.Token);
                        success = new string(buffer, 0, count).Contains(expected, StringComparison.Ordinal);
                    }
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
                {
                    // A probe error changes health, never terminates the gateway.
                }
                var previous = Health.Healthy;
                Health.Record(success);
                if (previous != Health.Healthy)
                    logger.LogInformation("Application Gateway destination {Destination} healthy: {Healthy}", Name, Health.Healthy);
                try { await Task.Delay(TimeSpan.FromSeconds(probe.IntervalSeconds), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }

        public void Dispose()
        {
            Lifecycle.Dispose();
            Client.Dispose();
            probeClient.Dispose();
        }
    }
}
