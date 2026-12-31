using System.Text.Json;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.Diagnostics;
using Aspire.ApplicationGatewaySimulator.Features.Routing;

namespace Aspire.ApplicationGatewaySimulator.Features.Waf;

// Each configured listener (or explicit path attachment) has independent rate
// state even when reusing the same immutable policy definition.
internal sealed partial class WafPolicyRegistry
{
    private readonly Dictionary<(string Listener, int PathIndex), (string Name, WafPolicy Policy)> _attachments = new();

    internal WafPolicyRegistry(GatewayConfiguration config, TimeProvider? time = null)
    {
        var definitions = config.WafPolicyFiles.ToDictionary(pair => pair.Key, pair =>
        {
            using var stream = File.OpenRead(pair.Value);
            ConfigurationValidation.Require(stream.Length is > 0 and <= 262144, "WAF policy file must be at most 256 KiB.");
            return JsonSerializer.Deserialize<WafDefinition>(stream, GatewayConfiguration.JsonOptions)
                ?? throw new InvalidOperationException("Empty WAF policy.");
        }, StringComparer.OrdinalIgnoreCase);
        // Validate even unattached policy files.
        foreach (var definition in definitions.Values) _ = new WafPolicy(definition, time ?? TimeProvider.System);

        foreach (var name in config.Listeners.Values.Select(listener => listener.WafPolicy).Append(config.WafPolicy))
            ConfigurationValidation.Require(name is null || definitions.ContainsKey(name), "Unknown WAF policy reference.");

        foreach (var rule in config.RoutingRules.Values)
        {
            Add(rule.Listener, -1, config.Listeners[rule.Listener].WafPolicy ?? config.WafPolicy);
            for (var index = 0; index < rule.Paths.Length; index++)
                if (rule.Paths[index].WafPolicy is { } name) Add(rule.Listener, index, name);
        }

        void Add(string listener, int path, string? name)
        {
            if (name is null) return;
            ConfigurationValidation.Require(definitions.ContainsKey(name), "Unknown WAF policy reference.");
            _attachments.Add((listener.ToUpperInvariant(), path), (name, new WafPolicy(definitions[name], time ?? TimeProvider.System)));
        }
    }

    internal async ValueTask<WafDecision> EvaluateAsync(HttpContext context, string listener, Target? target, GatewayAccessLog access, ILogger logger)
    {
        var key = listener.ToUpperInvariant();
        if (!_attachments.TryGetValue((key, target?.PathIndex ?? -1), out var attachment) &&
            !_attachments.TryGetValue((key, -1), out attachment)) return WafDecision.Allowed;
        return await attachment.Policy.EvaluateAsync(context, (rule, priority, action) =>
        {
            access.WafPolicyName = attachment.Name;
            access.WafRuleName = rule;
            access.WafAction = action;
            Write(logger, access.TransactionId, listener, attachment.Name, rule, priority, action);
        });
    }

    [LoggerMessage(EventId = 210, Level = LogLevel.Information,
        Message = "ApplicationGatewayFirewallLog TransactionId={TransactionId} ListenerName={ListenerName} Policy={Policy} Rule={Rule} Priority={Priority} Action={Action}")]
    private static partial void Write(ILogger logger, string transactionId, string listenerName, string policy, string rule, int priority, string action);
}
