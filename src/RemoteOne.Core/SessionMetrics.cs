namespace RemoteOne.Core;

/// <summary>画面会话运行的情况，供界面显示。网络线程写，界面线程读。</summary>
public sealed class SessionMetrics
{
    long _bytes, _frames, _latency = -1;
    volatile string _encoding = "";

    public long BytesReceived => Interlocked.Read(ref _bytes);

    /// <summary>画面更新的次数。</summary>
    public long Frames => Interlocked.Read(ref _frames);

    /// <summary>一来一回的时间；服务器不支持测量时为 null。</summary>
    public TimeSpan? Latency => Interlocked.Read(ref _latency) is >= 0 and var ticks ? TimeSpan.FromTicks(ticks) : null;

    /// <summary>画面用的编码。</summary>
    public string Encoding => _encoding;

    internal void AddBytes(int count) => Interlocked.Add(ref _bytes, count);
    internal void AddFrame() => Interlocked.Increment(ref _frames);
    internal void SetLatency(TimeSpan value) => Interlocked.Exchange(ref _latency, value.Ticks);
    internal void SetEncoding(string value) => _encoding = value;
}

/// <summary>统计收到多少字节，其余照原样交给里面的流。</summary>
internal sealed class MeteredStream(Stream inner, SessionMetrics metrics) : Stream
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        int read = await inner.ReadAsync(buffer, ct);
        metrics.AddBytes(read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int read = inner.Read(buffer);
        metrics.AddBytes(read);
        return read;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.WriteAsync(buffer, offset, count, ct);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
