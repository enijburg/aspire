using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Routing;

namespace Aspire.ApiManagementSimulator;

// Request-local state: no mutable variables are shared across requests.
internal sealed class PolicyContext
{
    private static readonly object Key = new();
    private readonly long _started;
    internal HttpContext Http { get; }
    internal PolicySettings Settings { get; }
    internal TimeProvider Clock { get; }
    internal PolicyServices? Services { get; }
    internal Dictionary<string, object?> Variables { get; } = new(StringComparer.Ordinal);
    internal string OriginalUrl { get; }
    internal string OriginalPath { get; }
    internal IQueryCollection OriginalQuery { get; }
    internal RouteValueDictionary MatchedParameters { get; set; }
    internal string? OperationId { get; set; }
    internal string? ApiId { get; set; }
    internal string? ProductId { get; set; }
    internal string? BackendId { get; set; }
    internal ForwardRequestOptions? ForwardOptions { get; set; }
    internal PolicyLocation? ForwardLocation { get; set; }
    internal Func<Task<bool>>? OnBackendHeaders { get; set; }
    internal PolicyLocation Location { get; set; } = new("global", "", null);
    private bool _requestCaptured;
    private bool _captureFailed;
    private PolicyRequestCaptureStream? _forwardCapture;
    internal Guid RequestId { get; } = Guid.NewGuid();
    internal DateTime Timestamp { get; }
    internal TimeSpan Elapsed => Clock.GetElapsedTime(_started);
    internal PolicyBody? RequestBody { get; set; }
    internal PolicyBody? ResponseBody { get; set; }
    internal PolicyError? LastError { get; set; }
    internal string Section { get; set; } = "inbound";
    internal bool RequestBodyChanged { get; set; }
    internal bool ResponseBodyChanged { get; set; }
    internal bool ResponseIsBuffered { get; set; }

    private PolicyContext(HttpContext http, PolicySettings settings, TimeProvider clock, PolicyServices? services)
    {
        Http = http;
        Settings = settings;
        Clock = clock;
        Services = services;
        OriginalUrl = http.Request.GetEncodedUrl();
        OriginalPath = http.Request.Path.Value ?? "";
        OriginalQuery = new QueryCollection(http.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));
        MatchedParameters = new RouteValueDictionary(http.Request.RouteValues);
        Timestamp = clock.GetUtcNow().UtcDateTime;
        _started = clock.GetTimestamp();
    }

    internal static PolicyContext Create(HttpContext http, PolicySettings settings, TimeProvider clock, PolicyServices? services)
    {
        var context = new PolicyContext(http, settings, clock, services);
        http.Items[Key] = context;
        return context;
    }

    internal static PolicyContext Get(HttpContext http) =>
        http.Items.TryGetValue(Key, out var value) && value is PolicyContext context
            ? context : throw new InvalidOperationException("Policy context is missing.");

    internal async Task CaptureRequestAsync()
    {
        if (_requestCaptured) return;
        if (_captureFailed) throw new PolicyBodyLimitException();
        var request = Http.Request;
        try
        {
            if (request.ContentLength > PolicySettings.MaxBodyBytes)
                throw new PolicyBodyLimitException();
            byte[] data;
            if (_forwardCapture is not null)
                data = await _forwardCapture.SnapshotAsync(Http.RequestAborted);
            else
            {
                request.EnableBuffering(bufferThreshold: 32 * 1024);
                data = await PolicyBody.ReadAsync(request.Body, Http.RequestAborted);
                request.Body.Position = 0;
            }
            RequestBody = data.Length == 0 ? null : new PolicyBody(data);
            _requestCaptured = true;
        }
        catch (PolicyBodyLimitException)
        {
            _captureFailed = true;
            throw;
        }
    }

    internal void PrepareForwardCapture()
    {
        if (_requestCaptured || _forwardCapture is not null) return;
        _forwardCapture = new PolicyRequestCaptureStream(Http.Request.Body, Http.Request.ContentLength);
        Http.Request.Body = _forwardCapture;
    }

    internal void FinishForwardCapture()
    {
        if (_forwardCapture is null) return;
        Http.Request.Body = _forwardCapture.Source;
        _forwardCapture.Dispose();
        _forwardCapture = null;
    }

    internal void SetRequestBody(string value)
    {
        var body = PolicyBody.FromText(value);
        RequestBody = body;
        _requestCaptured = true;
        RequestBodyChanged = true;
        var stream = new MemoryStream(body.Bytes, writable: false);
        Http.Response.RegisterForDispose(stream);
        Http.Request.Body = stream;
        Http.Request.ContentLength = body.Bytes.Length;
        Http.Request.Headers.Remove("Transfer-Encoding");
        Http.Request.Headers.Remove("Content-Encoding");
    }

    internal async Task SetResponseBodyAsync(string value)
    {
        var body = PolicyBody.FromText(value);
        ResponseBody = body;
        if (ResponseIsBuffered)
        {
            Http.Response.Body.SetLength(0);
            Http.Response.Body.Position = 0;
        }
        ResponseBodyChanged = true;
        Http.Response.ContentLength = body.Bytes.Length;
        Http.Response.Headers.Remove("Content-Encoding");
        Http.Response.Headers.Remove("Transfer-Encoding");
        await Http.Response.Body.WriteAsync(body.Bytes, Http.RequestAborted);
    }

    internal void ResetResponse()
    {
        Http.Response.Clear();
        if (ResponseIsBuffered)
        {
            Http.Response.Body.SetLength(0);
            Http.Response.Body.Position = 0;
        }
        ResponseBody = null;
        ResponseBodyChanged = true;
    }

    internal async Task ApplyRejectionAsync(PolicyOutcome failure)
    {
        LastError ??= failure.Error;
        ResetResponse();
        Http.Response.StatusCode = failure.Status;
        if (failure.Headers is { } headers)
            foreach (var (name, value) in headers) Http.Response.Headers[name] = value;
        if (failure.Body is { } body) await SetResponseBodyAsync(body);
    }

    internal void AssignVariable(string name, object? value)
    {
        if (Variables.TryGetValue(name, out var previous) && previous is ValidatedPolicyJwt)
            throw new InvalidOperationException("Validated JWT variables cannot be overwritten.");
        Variables[name] = value;
    }

    internal string? Metadata(string name) =>
        name == "Operation" && OperationId is not null ? OperationId :
        name == "Api" && ApiId is not null ? ApiId :
        name == "Product" && ApiId is not null ? ProductId :
        Settings.Options.PolicyMetadata.TryGetValue(name, out var value) ? value : null;
}

internal sealed record ValidatedPolicyJwt(System.Security.Claims.ClaimsPrincipal Principal);
internal sealed record PolicyLocation(string Scope, string Path, string? Id);
internal sealed record PolicyError(string Source, string Reason, string Message, string Section,
    string Scope, string Path, string? PolicyId);
internal sealed record PolicyBody(byte[] Bytes)
{
    internal static PolicyBody FromText(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > PolicySettings.MaxBodyBytes)
            throw new PolicyBodyLimitException();
        return new PolicyBody(Encoding.UTF8.GetBytes(text));
    }

    internal string Text() => Encoding.UTF8.GetString(Bytes);
    internal JsonObject Json() => JsonNode.Parse(Bytes) as JsonObject ??
        throw new InvalidOperationException("Expected a JSON object.");

    internal static async Task<byte[]> ReadAsync(Stream source, CancellationToken cancellationToken)
    {
        using var buffer = new BoundedPolicyStream();
        await source.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }
}

internal sealed class PolicyBodyLimitException() : InvalidOperationException("Policy body limit exceeded.") { }

internal sealed class BoundedPolicyStream : MemoryStream
{
    private void Check(long count)
    {
        if (count < 0 || Position + count > PolicySettings.MaxBodyBytes)
            throw new PolicyBodyLimitException();
    }
    public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
    public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
    public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    { Check(count); return base.WriteAsync(buffer, offset, count, cancellationToken); }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    { Check(buffer.Length); return base.WriteAsync(buffer, cancellationToken); }
    public override void SetLength(long value)
    {
        if (value > PolicySettings.MaxBodyBytes) throw new PolicyBodyLimitException();
        base.SetLength(value);
    }
}
