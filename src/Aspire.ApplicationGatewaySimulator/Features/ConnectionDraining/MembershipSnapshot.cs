using System.Text.Json;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;

namespace Aspire.ApplicationGatewaySimulator.Features.ConnectionDraining;

// This local test control plane can only deregister/re-register existing named
// destinations. It cannot change addresses, trust, listeners or routing.
internal sealed class MembershipSnapshot
{
    private readonly Dictionary<string, HashSet<string>> _deregistered;

    private MembershipSnapshot(Dictionary<string, HashSet<string>> deregistered) => _deregistered = deregistered;

    internal static MembershipSnapshot Load(string path, GatewayConfiguration config)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 65_536) throw new InvalidOperationException("Membership snapshot exceeds 64 KiB.");
        var state = JsonSerializer.Deserialize<Dictionary<string, string[]>>(stream, GatewayConfiguration.JsonOptions)
            ?? throw new InvalidOperationException("Membership snapshot cannot be null.");
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pool, names) in state)
        {
            if (!config.BackendPools.TryGetValue(pool, out var options) || names is null ||
                names.Any(name => name is null || !options.Destinations.ContainsKey(name)))
                throw new InvalidOperationException("Membership snapshot references an unknown pool or member.");
            var members = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            if (members.Count != names.Length || !result.TryAdd(pool, members))
                throw new InvalidOperationException("Membership snapshot contains duplicate entries.");
        }
        return new(result);
    }

    internal bool IsRegistered(string pool, string member) =>
        !_deregistered.TryGetValue(pool, out var names) || !names.Contains(member);
}
