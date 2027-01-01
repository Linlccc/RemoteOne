using System.IO.Compression;

namespace RemoteOne.Core.Vnc;

/// <summary>一条分成很多段发来的 zlib 流：每收到一段就交进来，再接着往下解压。</summary>
internal sealed class ZlibSections : IDisposable
{
    readonly FeedStream _feed = new();
    ZLibStream? _zlib;

    public void Feed(byte[] section) => _feed.Feed(section);

    /// <summary>解压出一些内容，至少 1 字节；已经交进来的都用完时返回 0。</summary>
    public int Read(Span<byte> buffer) => (_zlib ??= new(_feed, CompressionMode.Decompress)).Read(buffer);

    public void Dispose() => _zlib?.Dispose();

    sealed class FeedStream : Stream
    {
        byte[] _data = [];
        int _position;

        public void Feed(byte[] data)
        {
            // 服务器在每段末尾做 sync flush，解压器可能还没读走上一段的收尾字节
            _data = _position < _data.Length ? [.. _data.AsSpan(_position), .. data] : data;
            _position = 0;
        }

        public override int Read(Span<byte> buffer)
        {
            int n = Math.Min(buffer.Length, _data.Length - _position);
            _data.AsSpan(_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
