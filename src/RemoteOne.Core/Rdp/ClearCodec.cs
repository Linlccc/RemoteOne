using static RemoteOne.Core.Rdp.GraphicsPipeline;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// ClearCodec（MS-RDPEGFX 2.2.4.1），Windows 用它传文字、图标和界面。一张图由三层叠成：大片颜色、带缓存的竖条、零散的小图。
/// 缓存在整个连接期间有效，所以要按顺序逐张解码。像素在内存里依次是 R、G、B、255。
/// </summary>
internal sealed class ClearCodec
{
    const byte HasGlyph = 0x01, UseGlyph = 0x02, ResetCache = 0x04;
    const int GlyphCount = 4000, MaxGlyphArea = 1024, MaxBandHeight = 52, BandHeader = 11;

    readonly uint[]?[] _bars = new uint[32768][], _shortBars = new uint[16384][], _glyphs = new uint[GlyphCount][];
    int _nextBar, _nextShortBar;

    /// <param name="pixels">宽乘高个像素，进来时是原来的画面，没有被盖住的部分不变。</param>
    public void Decode(ReadOnlySpan<byte> data, Span<uint> pixels, int width)
    {
        var reader = new Reader(data);
        byte flags = reader.Byte();
        reader.Byte(); // 序号
        if ((flags & ResetCache) != 0) _nextBar = _nextShortBar = 0;
        int glyph = (flags & HasGlyph) != 0 ? reader.UInt16() : -1;
        if (glyph >= GlyphCount) throw Invalid();
        if ((flags & UseGlyph) != 0)
        {
            if (glyph < 0 || _glyphs[glyph] is not { } cached || cached.Length != pixels.Length) throw Invalid();
            cached.CopyTo(pixels);
            return;
        }
        if (!reader.IsEmpty)
        {
            int background = reader.Length32(), bands = reader.Length32(), images = reader.Length32();
            FillBackground(reader.Take(background), pixels);
            DrawBands(reader.Take(bands), pixels, width);
            DrawImages(reader.Take(images), pixels, width);
        }
        if (glyph >= 0 && pixels.Length <= MaxGlyphArea) _glyphs[glyph] = pixels.ToArray();
    }

    /// <summary>从左上角开始，一段一段的同色像素。</summary>
    static void FillBackground(ReadOnlySpan<byte> data, Span<uint> pixels)
    {
        for (var reader = new Reader(data); !reader.IsEmpty;)
        {
            uint color = Color(ref reader);
            int run = (int)Math.Min(Run(ref reader), (uint)pixels.Length);
            pixels[..run].Fill(color);
            pixels = pixels[run..];
        }
    }

    /// <summary>每个横条由一列列高度不超过 52 的竖条组成，竖条多半在缓存里。文字主要靠它。</summary>
    void DrawBands(ReadOnlySpan<byte> data, Span<uint> pixels, int width)
    {
        for (var reader = new Reader(data); reader.Remaining >= BandHeader;)
        {
            int left = reader.UInt16(), right = reader.UInt16(), top = reader.UInt16(), height = reader.UInt16() - top + 1;
            uint background = Color(ref reader);
            if (right < left || height is <= 0 or > MaxBandHeight) throw Invalid();
            for (int x = left; x <= right; x++)
            {
                uint[] bar = ReadBar(ref reader, height, background);
                if (x >= width) continue;
                for (int y = 0, at = top * width + x; y < Math.Min(height, bar.Length) && at < pixels.Length; y++, at += width) pixels[at] = bar[y];
            }
        }
    }

    uint[] ReadBar(ref Reader reader, int height, uint background)
    {
        int code = reader.UInt16();
        if ((code & 0x8000) != 0) return _bars[code & 0x7FFF] ?? [];

        uint[] middle;
        int start;
        if ((code & 0x4000) != 0) // 中间的一段在缓存里，位置可以不同
        {
            middle = _shortBars[code & 0x3FFF] ?? [];
            start = reader.Byte();
        }
        else
        {
            start = code & 0xFF;
            if ((code >> 8) - start is not (>= 0 and var count)) throw Invalid();
            middle = new uint[count];
            foreach (ref uint pixel in middle.AsSpan()) pixel = Color(ref reader);
            _shortBars[_nextShortBar] = middle;
            _nextShortBar = (_nextShortBar + 1) % _shortBars.Length;
        }
        if (start + middle.Length > height) throw Invalid();
        var bar = new uint[height];
        bar.AsSpan().Fill(background);
        middle.CopyTo(bar, start);
        _bars[_nextBar] = bar;
        _nextBar = (_nextBar + 1) % _bars.Length;
        return bar;
    }

    static void DrawImages(ReadOnlySpan<byte> data, Span<uint> pixels, int width)
    {
        for (var reader = new Reader(data); !reader.IsEmpty;)
        {
            int left = reader.UInt16(), top = reader.UInt16(), w = reader.UInt16(), h = reader.UInt16(), length = reader.Length32();
            byte codec = reader.Byte();
            var image = reader.Take(length);
            if (w == 0 || h == 0 || left + w > width || (top + h) * width > pixels.Length) throw Invalid();
            var target = new Target(pixels[(top * width + left)..], w, h, width);
            switch (codec)
            {
                case 0:
                    var raw = new Reader(image);
                    for (int i = 0; i < w * h; i++) target[i] = Color(ref raw);
                    break;
                case 1:
                    NsCodec(image, target);
                    break;
                case 2:
                    Palette(image, target);
                    break;
                default:
                    throw Unsupported();
            }
        }
    }

    /// <summary>大图里的一小块，按行连续编号。</summary>
    readonly ref struct Target(Span<uint> pixels, int width, int height, int stride)
    {
        readonly Span<uint> _pixels = pixels;
        public int Width => width;
        public int Height => height;
        public ref uint this[int index] => ref _pixels[index / width * stride + index % width];
    }

    /// <summary>调色板加行程：每段先是若干个起始色，接着依次画到结束色。</summary>
    static void Palette(ReadOnlySpan<byte> data, Target target)
    {
        var reader = new Reader(data);
        int count = reader.Byte(), at = 0, area = target.Width * target.Height;
        if (count is 0 or > 127) throw Invalid();
        Span<uint> colors = stackalloc uint[count];
        foreach (ref uint color in colors) color = Color(ref reader);
        int stopBits = count == 1 ? 1 : 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)count - 1);
        while (!reader.IsEmpty)
        {
            int code = reader.Byte(), stop = code & (1 << stopBits) - 1, start = stop - (code >> stopBits);
            if (stop >= count || start < 0) throw Invalid();
            for (uint run = Math.Min(Run(ref reader), (uint)(area - at)); run > 0; run--) target[at++] = colors[start];
            for (int i = start; i <= stop && at < area; i++) target[at++] = colors[i];
        }
    }

    /// <summary>NSCodec（MS-RDPNSC 2.2.2）：亮度、橙、绿三个平面各自压缩，色度可以减半。</summary>
    static void NsCodec(ReadOnlySpan<byte> data, Target target)
    {
        var reader = new Reader(data);
        int lumaLength = reader.Length32(), orangeLength = reader.Length32(), greenLength = reader.Length32();
        reader.Length32(); // 透明度，用不到
        int shift = reader.Byte() - 1, half = reader.Byte();
        reader.Take(2);
        if (shift is < 0 or > 6 || half > 1) throw Invalid();
        int lumaWidth = half == 0 ? target.Width : target.Width + 7 & ~7, chromaWidth = lumaWidth >> half, chromaHeight = target.Height + half >> half;
        byte[] luma = Plane(reader.Take(lumaLength), lumaWidth * target.Height);
        byte[] orange = Plane(reader.Take(orangeLength), chromaWidth * chromaHeight), green = Plane(reader.Take(greenLength), chromaWidth * chromaHeight);
        for (int y = 0, i = 0; y < target.Height; y++)
            for (int x = 0; x < target.Width; x++, i++)
            {
                int chroma = (y >> half) * chromaWidth + (x >> half);
                int l = luma[y * lumaWidth + x], co = (sbyte)(orange[chroma] << shift), cg = (sbyte)(green[chroma] << shift), t = l - cg;
                target[i] = 0xFF000000u | (uint)Math.Clamp(t - co, 0, 255) << 16 | (uint)Math.Clamp(l + cg, 0, 255) << 8 | (uint)Math.Clamp(t + co, 0, 255);
            }
    }

    static byte[] Plane(ReadOnlySpan<byte> data, int size)
    {
        const int Tail = 4; // 最后 4 个字节总是原样
        if (data.Length == size) return data.ToArray();
        if (data.Length is < Tail || size < Tail) throw Invalid();
        var plane = new byte[size];
        var rest = plane.AsSpan(0, size - Tail);
        for (var reader = new Reader(data[..^Tail]); !reader.IsEmpty;)
        {
            byte value = reader.Byte();
            int run = 1;
            if (!reader.IsEmpty && reader.Peek() == value) // 连着两个一样的，后面是长度
            {
                reader.Byte();
                run = reader.Byte() is < 255 and var factor ? factor + 2 : reader.Length32();
            }
            if (run > rest.Length) throw Invalid();
            rest[..run].Fill(value);
            rest = rest[run..];
        }
        if (!rest.IsEmpty) throw Invalid();
        data[^Tail..].CopyTo(plane.AsSpan(size - Tail));
        return plane;
    }

    static uint Color(ref Reader reader)
    {
        var bgr = reader.Take(3);
        return 0xFF000000u | (uint)bgr[0] << 16 | (uint)bgr[1] << 8 | bgr[2];
    }

    /// <summary>长度：1 个字节，放不下时换成 2 个，再放不下换成 4 个。</summary>
    static uint Run(ref Reader reader) =>
        reader.Byte() is < 0xFF and var one ? one : reader.UInt16() is < 0xFFFF and var two ? two : reader.UInt32();
}
