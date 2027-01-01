namespace RemoteOne.Core.Vnc;

/// <summary>ZRLE 解码（RFC 6143 §7.7.6）。整个会话共用一条 zlib 流，所以实例要跟着连接走。</summary>
/// <param name="highColor">服务器发的是 16 位色。</param>
internal sealed class ZrleDecoder(bool highColor = false) : IDisposable
{
    const int TileSize = 64;

    readonly ZlibSections _zlib = new();
    readonly byte[] _buffer = new byte[64 * 1024];
    readonly uint[] _palette = new uint[128];
    int _start, _end;

    /// <param name="pixels">目标画面（BGRA），<paramref name="stride"/> 以像素计。</param>
    public void Decode(byte[] compressed, Span<uint> pixels, int stride, int x, int y, int width, int height)
    {
        _zlib.Feed(compressed);
        for (int ty = 0; ty < height; ty += TileSize)
            for (int tx = 0; tx < width; tx += TileSize)
                DecodeTile(pixels[((y + ty) * stride + x + tx)..], stride, Math.Min(TileSize, width - tx), Math.Min(TileSize, height - ty));
    }

    void DecodeTile(Span<uint> tile, int stride, int width, int height)
    {
        int mode = ReadByte();
        switch (mode)
        {
            case 0:
                for (int row = 0; row < height; row++)
                    for (int col = 0; col < width; col++)
                        tile[row * stride + col] = ReadPixel();
                break;
            case 1:
                uint solid = ReadPixel();
                for (int row = 0; row < height; row++) tile.Slice(row * stride, width).Fill(solid);
                break;
            case >= 2 and <= 16:
                ReadPalette(mode);
                int bits = mode == 2 ? 1 : mode <= 4 ? 2 : 4;
                for (int row = 0; row < height; row++)
                {
                    int current = 0, left = 0;
                    for (int col = 0; col < width; col++)
                    {
                        if (left == 0) (current, left) = (ReadByte(), 8);
                        left -= bits;
                        tile[row * stride + col] = _palette[Index((current >> left) & ((1 << bits) - 1), mode)];
                    }
                }
                break;
            case 128:
                for (int at = 0, total = width * height; at < total;)
                {
                    uint color = ReadPixel();
                    at = FillRun(tile, stride, width, at, ReadRunLength(), total, color);
                }
                break;
            case >= 130:
                int count = mode - 128;
                ReadPalette(count);
                for (int at = 0, total = width * height; at < total;)
                {
                    int code = ReadByte();
                    int run = (code & 128) != 0 ? ReadRunLength() : 1;
                    at = FillRun(tile, stride, width, at, run, total, _palette[Index(code & 127, count)]);
                }
                break;
            default:
                throw new RemoteSessionException($"无效的 ZRLE 子编码 {mode}");
        }
    }

    static int Index(int index, int count) =>
        index < count ? index : throw new RemoteSessionException("ZRLE 调色板索引越界");

    static int FillRun(Span<uint> tile, int stride, int width, int at, int run, int total, uint color)
    {
        if (run > total - at) throw new RemoteSessionException("ZRLE 游程超出区块");
        for (int end = at + run; at < end;)
        {
            int col = at % width, n = Math.Min(width - col, end - at);
            tile.Slice(at / width * stride + col, n).Fill(color);
            at += n;
        }
        return at;
    }

    void ReadPalette(int count)
    {
        for (int i = 0; i < count; i++) _palette[i] = ReadPixel();
    }

    int ReadRunLength()
    {
        int length = 1, b;
        do
        {
            b = ReadByte();
            length += b;
            if (length > TileSize * TileSize) throw new RemoteSessionException("ZRLE 游程过长");
        } while (b == 255);
        return length;
    }

    // CPIXEL：24 位深小端格式在线上只传 B、G、R 三字节；16 位色是完整的两字节
    uint ReadPixel() => highColor ? Expand((uint)(ReadByte() | ReadByte() << 8)) : (uint)(ReadByte() | ReadByte() << 8 | ReadByte() << 16);

    /// <summary>16 位色（R5 G6 B5）换成 24 位，最亮的仍是 255。</summary>
    public static uint Expand(uint pixel)
    {
        uint r = pixel >> 11, g = pixel >> 5 & 63, b = pixel & 31;
        return (r << 3 | r >> 2) << 16 | (g << 2 | g >> 4) << 8 | b << 3 | b >> 2;
    }

    int ReadByte()
    {
        if (_start == _end)
        {
            _start = 0;
            _end = _zlib.Read(_buffer);
            if (_end == 0) throw new RemoteSessionException("ZRLE 数据不完整");
        }
        return _buffer[_start++];
    }

    public void Dispose() => _zlib.Dispose();
}
