using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace Aspire.ApplicationGatewaySimulator.Features.Waf;

// Reads only the bounded prefix required by the selected policy. The original
// content stream is never replaced with an empty or truncated body.
internal sealed class WafBodyReader(HttpContext context, WafDefinition definition)
{
    private byte[]? _prefix;
    private int _length;
    private bool _endOfBody;
    private WafBodySnapshot? _snapshot;

    internal async ValueTask<bool> ExceedsSizeAsync()
    {
        if (!definition.RequestBodyEnforcement) return false;
        var maximum = definition.MaxRequestBodySizeInKb * 1024;
        if (context.Request.ContentLength is { } knownLength) return knownLength > maximum;
        await ReadPrefixAsync();
        return _length > maximum;
    }

    internal async ValueTask<WafBodySnapshot> InspectAsync()
    {
        if (_snapshot is not null) return _snapshot;
        if (!definition.RequestBodyCheck ||
            !MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type) ||
            (type.CharSet is { } charset && !charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase)) ||
            (context.Request.Headers.ContentEncoding.Count > 0 &&
                !context.Request.Headers.ContentEncoding.ToString().Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return _snapshot = WafBodySnapshot.Unavailable;

        var mediaType = type.MediaType?.ToLowerInvariant();
        if (mediaType is not ("application/x-www-form-urlencoded" or "application/json" or "application/soap+xml" or "application/xml" or "text/xml"))
            return _snapshot = WafBodySnapshot.Unavailable;
        await ReadPrefixAsync();
        var limit = definition.RequestBodyInspectionLimitInKb * 1024;
        var length = Math.Min(limit, _length);
        var truncated = _length > limit || !_endOfBody;
        return _snapshot = WafBodySnapshot.Create(mediaType, _prefix!.AsMemory(0, length), truncated);
    }

    private async ValueTask ReadPrefixAsync()
    {
        if (_prefix is not null) return;
        if (context.Request.ContentLength == 0 || context.Request.Body == Stream.Null ||
            context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false)
        {
            _prefix = [];
            _endOfBody = true;
            return;
        }
        var readLimit = Math.Max(definition.RequestBodyCheck ? definition.RequestBodyInspectionLimitInKb : 0,
            definition.RequestBodyEnforcement && context.Request.ContentLength is null ? definition.MaxRequestBodySizeInKb : 0) * 1024 + 1;
        if (context.Request.ContentLength is { } knownLength)
            readLimit = (int)Math.Min(readLimit, knownLength);
        var original = context.Request.Body;
        var buffer = new byte[readLimit];
        while (_length < buffer.Length)
        {
            var count = await original.ReadAsync(buffer.AsMemory(_length), context.RequestAborted);
            if (count == 0) { _endOfBody = true; break; }
            _length += count;
        }
        if (context.Request.ContentLength == _length) _endOfBody = true;
        _prefix = buffer;
        // The proxy continues to read the uninspected remainder from the original stream.
        if (_length > 0)
            context.Request.Body = new PrefixReplayStream(buffer.AsMemory(0, _length), original);
    }
}

internal sealed class WafBodySnapshot
{
    internal static readonly WafBodySnapshot Unavailable = new(null, null);
    private readonly string? _raw;
    private readonly Dictionary<string, List<string>>? _args;

    private WafBodySnapshot(string? raw, Dictionary<string, List<string>>? args)
    {
        _raw = raw;
        _args = args;
    }

    internal bool Supports(WafVariable variable) =>
        variable == WafVariable.RequestBody ? _raw is not null : _args is not null;

    internal IEnumerable<string> Values(WafMatchVariable variable) =>
        variable.VariableName == WafVariable.RequestBody ? _raw is null ? [] : [_raw] :
        _args is not null && _args.TryGetValue(variable.Selector!, out var values) ? values : [];

    internal static WafBodySnapshot Create(string mediaType, ReadOnlyMemory<byte> bytes, bool truncated)
    {
        var raw = Encoding.UTF8.GetString(bytes.Span);
        if (mediaType == "application/x-www-form-urlencoded")
        {
            var args = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var pairs = raw.Split('&');
            // A partial last field is not a complete parsed argument.
            foreach (var pair in pairs.Take(truncated ? pairs.Length - 1 : pairs.Length))
            {
                if (pair.Length == 0) continue;
                var parts = pair.Split('=', 2);
                Add(args, WebUtility.UrlDecode(parts[0]), parts.Length == 2 ? WebUtility.UrlDecode(parts[1]) : "");
            }
            return new(raw, args);
        }
        if (mediaType == "application/json")
        {
            if (truncated) return Unavailable;
            try
            {
                using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
                var args = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return Unavailable;
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)
                        Add(args, property.Name, property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : property.Value.GetRawText());
                return new(null, args);
            }
            catch (JsonException) { return Unavailable; }
        }
        return new(raw, null); // XML is raw text only; no XML parser or external entity access.
    }

    private static void Add(Dictionary<string, List<string>> args, string name, string value)
    {
        if (!args.TryGetValue(name, out var values)) args.Add(name, values = []);
        values.Add(value);
    }
}

// Replays the consumed prefix once; the underlying stream is owned by Kestrel.
internal sealed class PrefixReplayStream(ReadOnlyMemory<byte> prefix, Stream remainder) : Stream
{
    private int _offset;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        if (_offset == prefix.Length) return remainder.Read(buffer);
        var count = Math.Min(buffer.Length, prefix.Length - _offset);
        prefix.Span.Slice(_offset, count).CopyTo(buffer);
        _offset += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_offset == prefix.Length) return remainder.ReadAsync(buffer, cancellationToken);
        var count = Math.Min(buffer.Length, prefix.Length - _offset);
        prefix.Span.Slice(_offset, count).CopyTo(buffer.Span);
        _offset += count;
        return ValueTask.FromResult(count);
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
