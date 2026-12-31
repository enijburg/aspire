namespace Aspire.ApplicationGatewaySimulator.Features.Waf;

// Single-process sliding window; counters are scoped to a policy attachment
// and rule. Bounded queue and group cardinality prevent unbounded state.
internal sealed class WafRateLimit(int threshold, TimeSpan window, TimeProvider time)
{
    internal const int MaximumGroups = 256;
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<long>> _groups = new(StringComparer.Ordinal);

    internal bool Exceeded(string group)
    {
        lock (_gate)
        {
            var now = time.GetTimestamp();
            if (!_groups.TryGetValue(group, out var requests))
            {
                if (_groups.Count == MaximumGroups)
                {
                    foreach (var pair in _groups)
                        Expire(pair.Value, now);
                    foreach (var expired in _groups.Where(pair => pair.Value.Count == 0).Select(pair => pair.Key).ToArray())
                        _groups.Remove(expired);
                    // Do not silently allow untracked requests if local capacity is exhausted.
                    if (_groups.Count == MaximumGroups) return true;
                }
                requests = new Queue<long>();
                _groups.Add(group, requests);
            }
            Expire(requests, now);
            if (requests.Count >= threshold) return true;
            requests.Enqueue(now);
            return false;
        }
    }

    private void Expire(Queue<long> requests, long now)
    {
        while (requests.TryPeek(out var oldest) && time.GetElapsedTime(oldest, now) >= window)
            requests.Dequeue();
    }
}
