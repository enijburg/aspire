using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static Aspire.ApiManagementSimulator.PolicySyntax;

namespace Aspire.ApiManagementSimulator;

// Local exact sliding-window limit. Counters live for the lifetime of this policy instance.
internal sealed class RateLimitByKeyPolicy
{
    private const int MaxKeys = 1024;
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<long>> _buckets = new(StringComparer.Ordinal);
    private readonly Func<HttpContext, string?> _keySelector;
    private readonly TimeProvider _clock;
    private readonly int _calls;
    private readonly TimeSpan _window;
    private readonly string _retryHeader;
    private readonly string? _remainingHeader, _totalHeader;
    private long _lastSweep;

    private RateLimitByKeyPolicy(Func<HttpContext, string?> keySelector, TimeProvider clock, int calls,
        int seconds, string retryHeader, string? remainingHeader, string? totalHeader)
    {
        _keySelector = keySelector;
        _clock = clock;
        _calls = calls;
        _window = TimeSpan.FromSeconds(seconds);
        _retryHeader = retryHeader;
        _remainingHeader = remainingHeader;
        _totalHeader = totalHeader;
        _lastSweep = clock.GetTimestamp();
    }

    internal static RateLimitByKeyPolicy Parse(XElement element, string? protectedHeader,
        HashSet<string> validatedTokenVariables, TimeProvider clock)
    {
        Attributes(element, "calls", "renewal-period", "counter-key", "retry-after-header-name",
            "remaining-calls-header-name", "total-calls-header-name");
        Empty(element);
        var calls = BoundedInteger(element, "calls", 10000);
        var seconds = BoundedInteger(element, "renewal-period", 300);
        var key = (string?)element.Attribute("counter-key") ??
            throw new InvalidOperationException("A counter key is required.");

        var retry = ResponseHeader(element, "retry-after-header-name") ?? "Retry-After";
        var remaining = ResponseHeader(element, "remaining-calls-header-name");
        var total = ResponseHeader(element, "total-calls-header-name");
        var headers = new[] { retry, remaining, total }.OfType<string>().ToArray();
        if (headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Length ||
            headers.Any(header => string.Equals(header, protectedHeader, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Rate limit response headers must be distinct and unprotected.");
        }
        return new RateLimitByKeyPolicy(CompileKey(key, protectedHeader, validatedTokenVariables),
            clock, calls, seconds, retry, remaining, total);
    }

    internal Task<PolicyOutcome> ApplyAsync(HttpContext context)
    {
        var key = _keySelector(context);
        if (string.IsNullOrWhiteSpace(key) || key.Length > 512 || key.Any(char.IsControl))
        {
            return Task.FromResult(PolicyOutcome.Reject(PolicyContext.Get(context), 400,
                "rate-limit-by-key", "InvalidCounterKey", "Rate limit counter key is invalid."));
        }

        int remaining;
        int retryAfter;
        bool allowed;
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            if (_clock.GetElapsedTime(_lastSweep, now) >= _window ||
                (!_buckets.ContainsKey(key) && _buckets.Count >= MaxKeys))
            {
                foreach (var existing in _buckets.ToArray())
                {
                    Expire(existing.Value, now);
                    if (existing.Value.Count == 0)
                    {
                        _buckets.Remove(existing.Key);
                    }
                }
                _lastSweep = now;
            }

            if (!_buckets.TryGetValue(key, out var bucket))
            {
                if (_buckets.Count >= MaxKeys)
                {
                    // Fail closed rather than evict a live counter or allow unbounded growth.
                    return Task.FromResult(PolicyOutcome.Reject(PolicyContext.Get(context), 503,
                        "rate-limit-by-key", "CounterCapacityExceeded", "Rate limit counter capacity exceeded."));
                }
                bucket = new Queue<long>();
                _buckets.Add(key, bucket);
            }
            Expire(bucket, now);
            allowed = bucket.Count < _calls;
            if (allowed)
            {
                bucket.Enqueue(now);
            }
            remaining = _calls - bucket.Count;
            retryAfter = allowed ? 0 : Math.Max(1, (int)Math.Ceiling(
                (_window - _clock.GetElapsedTime(bucket.Peek(), now)).TotalSeconds));
        }

        if (_remainingHeader is { } remainingHeader)
        {
            context.Response.Headers[remainingHeader] = remaining.ToString(CultureInfo.InvariantCulture);
        }
        if (_totalHeader is { } totalHeader)
        {
            context.Response.Headers[totalHeader] = _calls.ToString(CultureInfo.InvariantCulture);
        }
        if (!allowed)
        {
            var headers = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(StringComparer.OrdinalIgnoreCase)
            {
                [_retryHeader] = retryAfter.ToString(CultureInfo.InvariantCulture)
            };
            if (_remainingHeader is { } remainingName) headers[remainingName] = remaining.ToString(CultureInfo.InvariantCulture);
            if (_totalHeader is { } totalName) headers[totalName] = _calls.ToString(CultureInfo.InvariantCulture);
            return Task.FromResult(PolicyOutcome.Reject(PolicyContext.Get(context), 429,
                "rate-limit-by-key", "RateLimitExceeded", "Rate limit exceeded.", headers: headers));
        }
        return Task.FromResult(PolicyOutcome.Continue);
    }

    private void Expire(Queue<long> bucket, long now)
    {
        while (bucket.TryPeek(out var timestamp) && _clock.GetElapsedTime(timestamp, now) >= _window)
        {
            bucket.Dequeue();
        }
    }

    private static Func<HttpContext, string?> CompileKey(string expression, string? protectedHeader,
        HashSet<string> validatedTokenVariables)
    {
        if (expression == "@(context.Request.IpAddress)")
        {
            return context => context.Connection.RemoteIpAddress?.ToString();
        }

        // Recognize only these exact APIM expression shapes; never execute user-supplied code.
        if (TrustedHeaderExpression.Compile(expression, protectedHeader) is { } header)
        {
            return header;
        }

        var jwt = Regex.Match(expression,
            """\A@\(\(\(Jwt\)context\.Variables\["([^"]+)"\]\)\.Claims\.GetValueOrDefault\("([^"]+)",\s*""\)\)\z""",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        if (jwt.Success)
        {
            var variable = jwt.Groups[1].Value;
            var claim = jwt.Groups[2].Value;
            if (!validatedTokenVariables.Contains(variable) || claim.Length > 256 || claim.Any(char.IsControl))
            {
                throw new InvalidOperationException("A JWT rate limit must reference an earlier validated token variable.");
            }
            return context => ValidateJwtPolicy.ReadValidatedClaim(context, variable, claim);
        }

        var literal = Literal(expression);
        if (string.IsNullOrWhiteSpace(literal) || literal.Length > 512)
        {
            throw new InvalidOperationException("Invalid literal rate limit counter key.");
        }
        return _ => literal;
    }

    private static int BoundedInteger(XElement element, string name, int maximum)
    {
        if (!int.TryParse(Required(element, name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value < 1 || value > maximum)
        {
            throw new InvalidOperationException("Invalid rate limit " + name + ".");
        }
        return value;
    }

    private static string? ResponseHeader(XElement element, string attribute)
    {
        if (element.Attribute(attribute) is not { } value)
        {
            return null;
        }
        var name = Literal(value.Value);
        if (!Aspire.GatewaySimulators.SyntheticKey.IsHeaderName(name) || ForbiddenHeader(name))
        {
            throw new InvalidOperationException("Invalid rate limit response header.");
        }
        return name;
    }
}
