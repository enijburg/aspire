using System.Globalization;
using Aspire.ApplicationGatewaySimulator.Features.Configuration;

namespace Aspire.ApplicationGatewaySimulator.Features.HealthProbes;

internal sealed class ProbeHealth(int threshold)
{
    private int _failures;
    private volatile bool _healthy;
    internal bool Healthy => _healthy;

    internal void Record(bool success)
    {
        if (success)
        {
            _failures = 0;
            _healthy = true;
        }
        else if (++_failures >= threshold)
        {
            _failures = threshold;
            _healthy = false;
        }
    }

    internal static void Validate(ProbeOptions probe)
    {
        ConfigurationValidation.Require(ConfigurationValidation.ValidPath(probe.Path) &&
            (probe.Host is null || ConfigurationValidation.IsHost(probe.Host)) &&
            probe.Protocol is null or "http" or "https" &&
            (probe.Port is null or (> 0 and <= 65535)) &&
            probe.IntervalSeconds is >= 1 and <= 86400 && probe.TimeoutSeconds is >= 1 and <= 86400 &&
            probe.UnhealthyThreshold is >= 1 and <= 100 && (probe.BodyContains?.Length ?? 0) <= 4090,
            "Invalid health probe settings.");
        _ = ParseStatusCodes(probe.StatusCodes);
    }

    internal static (int min, int max)[] ParseStatusCodes(string text) => text.Split(',').Select(range =>
    {
        var values = range.Split('-');
        if (values.Length is < 1 or > 2 ||
            !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var min) ||
            !int.TryParse(values[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var max) ||
            min < 100 || max > 599 || min > max)
            throw new InvalidOperationException("Invalid health probe status range.");
        return (min, max);
    }).ToArray();
}
