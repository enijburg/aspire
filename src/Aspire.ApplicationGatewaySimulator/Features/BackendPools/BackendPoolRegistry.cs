using System.Net;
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

    internal BackendPoolRegistry(GatewayConfiguration configuration, ILogger logger)
    {
        try
        {
            foreach (var rule in configuration.RoutingRules.Values)
            {
                if (rule.Pool is not null) Register(rule.Pool, rule.Settings!);
                foreach (var path in rule.Paths) Register(path.Pool, path.Settings);
            }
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
            var pool = new Pool(settings);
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
                pool.Members.Add(new Member(name, uri, invoker, probeClient, probeUri, probeHost, probe, logger));
            }
        }
    }

    internal Pool Get(Target target) => _pools[Key(target.Pool, target.Settings)];

    private static (string, string) Key(string pool, string settings) =>
        (pool.ToUpperInvariant(), settings.ToUpperInvariant());

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_pools.Values.SelectMany(pool => pool.Members).Select(member => member.RunProbeAsync(stoppingToken)));

    public override void Dispose()
    {
        base.Dispose();
        foreach (var member in _pools.Values.SelectMany(pool => pool.Members)) member.Dispose();
        _tls.Dispose();
    }

    internal sealed class Pool(BackendSettingsOptions settings)
    {
        private int _position = -1;
        internal BackendSettingsOptions Settings { get; } = settings;
        internal List<Member> Members { get; } = [];
        internal Member? Choose()
        {
            var healthy = Members.Where(member => member.Health.Healthy).ToArray();
            if (healthy.Length == 0) return null;
            var index = (uint)Interlocked.Increment(ref _position) % (uint)healthy.Length;
            return healthy[index];
        }
    }

    internal sealed class Member(string name, Uri address, HttpMessageInvoker client, HttpClient probeClient,
        Uri probeUri, string probeHost, ProbeOptions probe, ILogger logger) : IDisposable
    {
        private readonly (int min, int max)[] _accepted = ProbeHealth.ParseStatusCodes(probe.StatusCodes);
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
                    logger.LogInformation("Application Gateway destination {Destination} healthy: {Healthy}", name, Health.Healthy);
                try { await Task.Delay(TimeSpan.FromSeconds(probe.IntervalSeconds), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }

        public void Dispose()
        {
            Client.Dispose();
            probeClient.Dispose();
        }
    }
}
