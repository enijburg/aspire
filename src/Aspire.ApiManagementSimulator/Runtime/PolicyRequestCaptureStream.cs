namespace Aspire.ApiManagementSimulator;

// A post-forward policy may need the original request body. Tee only bytes that
// the proxy actually reads, never reject or read ahead unless a policy asks for it.
internal sealed class PolicyRequestCaptureStream(Stream source, long? expectedLength) : Stream
{
    private readonly MemoryStream _snapshot = new();
    private long _observed;
    private bool _end, _overflow;
    internal Stream Source => source;
    public override bool CanRead => source.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        var count = source.Read(buffer);
        Observe(buffer[..count], buffer.Length > 0);
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = await source.ReadAsync(buffer, cancellationToken);
        Observe(buffer.Span[..count], buffer.Length > 0);
        return count;
    }

    private void Observe(ReadOnlySpan<byte> bytes, bool nonemptyRead)
    {
        _observed += bytes.Length;
        if (nonemptyRead && bytes.Length == 0) _end = true;
        if (_overflow) return;
        if (_observed > PolicySettings.MaxBodyBytes)
        {
            _overflow = true;
            _snapshot.SetLength(0);
            return;
        }
        _snapshot.Write(bytes);
    }

    internal async Task<byte[]> SnapshotAsync(CancellationToken cancellationToken)
    {
        if (_overflow || expectedLength > PolicySettings.MaxBodyBytes) throw new PolicyBodyLimitException();
        // Normally the proxy has consumed the whole body. If the backend stopped
        // reading early, complete the capture only on actual policy demand.
        var buffer = new byte[8192];
        while (!_end && (expectedLength is null || _observed < expectedLength))
        {
            var count = await ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0) break;
            if (_overflow) throw new PolicyBodyLimitException();
        }
        if (expectedLength is { } length && _observed != length)
            throw new InvalidOperationException("Request body capture was incomplete.");
        return _snapshot.ToArray();
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing) _snapshot.Dispose();
        base.Dispose(disposing);
    }
}
