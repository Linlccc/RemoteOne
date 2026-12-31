using System.Numerics;
using System.Runtime.Intrinsics;

namespace RemoteOne.Core.Vnc;

/// <summary>
/// 苹果“屏幕共享”的自适应编码（Multi-Variant Stream，编号 1011）。苹果没有公开规格，格式来自公开的逆向资料（noVNC-ARD 项目）。
/// 画面按 8×8 分块，用类似 JPEG 的方式有损压缩：先发整块更新，之后可能再发局部更新补上细节。
/// 局部更新和缓存都依赖之前的内容，所以实例要跟着连接走；数据有误时抛出 <see cref="RemoteSessionException"/>，之后不能再用。
/// </summary>
internal sealed class MvsDecoder
{
    const int TileSize = 8, Count = TileSize * TileSize;
    const int CacheSize = 65000, CachedRed = 15, CachedBlue = 20, CacheEntry = Count + CachedRed + CachedBlue;
    const uint White = 0xFFFFFF, Black = 0;

    /// <summary>之字形顺序的第几个系数，对应按行排列的哪个位置。</summary>
    static readonly byte[] Zigzag = MakeZigzag();

    /// <summary>第 u 组是第 u 个频率在 8 个像素上的值。</summary>
    static readonly float[] Waves = MakeWaves();

    static readonly HuffmanTable ChromaTable = new();

    readonly byte[] _lumaQuant = new byte[Count], _chromaQuant = new byte[Count];
    readonly int[] _luma = new int[Count], _blue = new int[Count], _red = new int[Count];
    readonly uint[] _tile = new uint[Count], _lastDct = new uint[Count];

    // 每个屏幕块在最近一次整块更新里的内容，局部更新只发和它的差别
    int _width, _height, _columns;
    TileState[] _tiles = [];
    sbyte[] _baseline = [];
    uint _update;

    // 局部更新解出的块依次存进环形缓存，之后可以按编号再用；0 号不用
    sbyte[]? _cache;
    int _cacheWritten, _cacheLoaded;
    bool _cacheWrapped;

    struct TileState
    {
        public uint Update;
        /// <summary>内容与哪个块相同；-1 表示不是照抄来的。</summary>
        public int Source;
        public short SourceX, SourceY;
        public byte Threshold;
        public bool HasBaseline;
        public sbyte Blue, Red;
    }

    /// <param name="pixels">整个画面（B G R X）。</param>
    public void Decode(ReadOnlySpan<byte> data, Span<uint> pixels, int screenWidth, int screenHeight, int x, int y, int width, int height)
    {
        if ((screenWidth, screenHeight) != (_width, _height))
        {
            (_width, _height, _columns) = (screenWidth, screenHeight, Blocks(screenWidth));
            _tiles = new TileState[_columns * Blocks(screenHeight)];
            _baseline = new sbyte[_tiles.Length * Count];
        }
        switch (data.IsEmpty ? -1 : data[0])
        {
            case 0:
                DecodeFull(data, pixels, new(x, y, width, height));
                break;
            case 1:
                DecodePartial(data, pixels, new(x, y, width, height));
                break;
            case 2:
                if (data.Length != 1 + 2 * Count) throw Invalid("量化表长度不对");
                data.Slice(1, Count).CopyTo(_lumaQuant);
                data[(1 + Count)..].CopyTo(_chromaQuant);
                break;
            default:
                throw Invalid("未知的更新类型");
        }
    }

    static int Blocks(int pixels) => (pixels + TileSize - 1) / TileSize;

    static RemoteSessionException Invalid(string reason) => new("MVS 数据无效：" + reason);

    // ---------------------------------------------------------------- 整块更新

    void DecodeFull(ReadOnlySpan<byte> data, Span<uint> pixels, PixelRegion region)
    {
        if (data.Length < 6) throw Invalid("数据太短");
        int low = data[1], high = data[2], bodyAt = data[3] << 16 | data[4] << 8 | data[5];
        if (bodyAt < 6 || bodyAt > data.Length) throw Invalid("内容位置越界");
        var kinds = new BitReader(data[6..bodyAt]);
        var body = new BitReader(data[bodyAt..]);
        kinds.Read(1); // 用途不明，苹果自己的客户端也不看

        _update++;
        int luma = 0, blue = 0, red = 0, lastDct = -1; // 直流分量是和上一个 DCT 块的差，中间可能隔着别的块
        uint solid = Black, one = White, zero = 0xB5D5FE;
        int columns = Blocks(region.Width), total = columns * Blocks(region.Height);
        for (int i = 0; i < total;)
        {
            int kind = kinds.Read(3), run = ReadRun(ref kinds);
            if (run > total - i) throw Invalid("块数超出范围");
            for (int end = i + run; i < end; i++)
            {
                int x = region.X + i % columns * TileSize, y = region.Y + i / columns * TileSize;
                int index = y / TileSize * _columns + x / TileSize;
                ref var state = ref _tiles[index];
                (state.Update, state.Source) = (_update, -1);
                switch (kind)
                {
                    case 0:
                        _tile.AsSpan().Fill(White);
                        break;
                    case 1: // 同前一块；一行的第一块接着上一行的最后一块
                        int previous = Math.Max(i - 1, 0);
                        (state.Source, state.SourceX, state.SourceY) = (index - 1,
                            (short)(region.X + previous % columns * TileSize), (short)(region.Y + previous / columns * TileSize));
                        CopyTile(pixels, state.SourceX, state.SourceY, x, y, region);
                        continue;
                    case 2: // 同上面一块
                        (state.Source, state.SourceX, state.SourceY) = (index - _columns, (short)x, (short)(y - TileSize));
                        CopyTile(pixels, x, y - TileSize, x, y, region);
                        continue;
                    case 3:
                        DrawBitmap(ref body, White, Black);
                        break;
                    case 4:
                        bool twoColors = body.Read(1) == 1, reuse = body.Read(1) == 1;
                        if (twoColors)
                        {
                            if (!reuse) (one, zero) = (ReadColor(ref body), ReadColor(ref body));
                            DrawBitmap(ref body, one, zero);
                            break;
                        }
                        if (!reuse) solid = ReadColor(ref body);
                        _tile.AsSpan().Fill(solid);
                        break;
                    case 5:
                        if (body.Read(1) == 1) // 同上一个 DCT 块
                        {
                            if (lastDct < 0) throw Invalid("没有可以重复的块");
                            _baseline.AsSpan(lastDct * Count, Count).CopyTo(_baseline.AsSpan(index * Count));
                            var from = _tiles[lastDct];
                            (state.Threshold, state.HasBaseline, state.Blue, state.Red) = (from.Threshold, true, from.Blue, from.Red);
                        }
                        else
                        {
                            bool sameColor = body.Read(1) == 1;
                            int threshold = body.Read(1) == 1 ? high : low;
                            if (!sameColor)
                            {
                                blue = (blue / 2 - ReadDc(ref body)) * 2;
                                red = (red / 2 - ReadDc(ref body)) * 2;
                            }
                            luma -= ReadDc(ref body);
                            ReadLuma(ref body, luma, threshold, _baseline.AsSpan(index * Count, Count));
                            (state.Threshold, state.HasBaseline, state.Blue, state.Red) = ((byte)threshold, true, (sbyte)blue, (sbyte)red);
                            Array.Clear(_blue);
                            Array.Clear(_red);
                            (_blue[0], _red[0]) = (blue, red);
                            Render(_lastDct);
                        }
                        lastDct = index;
                        PutTile(_lastDct, pixels, x, y, region);
                        continue;
                    default:
                        LoadCached(kind == 6 ? body.Read(16) : _cacheLoaded + 1);
                        break;
                }
                PutTile(_tile, pixels, x, y, region);
            }
        }
        if (kinds.Read(8) != 'm' || body.Read(8) != 'm') throw Invalid("结尾不对");
    }

    static int ReadRun(ref BitReader bits)
    {
        if (bits.Read(1) == 0) return 1;
        int run = bits.Read(4);
        if (run < 15) return run + 2;
        int value = 0;
        for (int shift = 0; shift <= 14; shift += 7)
        {
            int part = bits.Read(8);
            if (shift == 14) return (value | part << shift) + 17; // 第三个字节 8 位都是数值
            value |= (part & 127) << shift;
            if (part < 128) break;
        }
        return value + 17;
    }

    void ReadLuma(ref BitReader bits, int dc, int threshold, Span<sbyte> baseline)
    {
        Array.Clear(_luma);
        baseline.Clear();
        _luma[0] = dc;
        for (int at = 1; at < Count;)
        {
            int value;
            if (bits.Read(1) == 1) value = ReadAc(ref bits, at) * Step(at, threshold);
            else
            {
                int code = bits.Read(2);
                if (code == 0)
                {
                    at++;
                    continue;
                }
                if (code == 1)
                {
                    if (bits.Read(1) == 0) break;
                    int skip = 3 + bits.Read(2);
                    if (skip == 6)
                    {
                        int more;
                        do skip += more = bits.Read(3);
                        while (more == 7 && at + skip < Count);
                    }
                    at += skip;
                    continue;
                }
                value = code == 2 ? Step(at, threshold) : -Step(at, threshold);
            }
            baseline[at] = (sbyte)value;
            _luma[at++] = value;
        }
        baseline[0] = (sbyte)dc;
    }

    /// <summary>系数的精度：阈值以内的低频更细。</summary>
    static int Step(int at, int threshold) =>
        threshold > 14 ? (at <= 5 || at < threshold ? 2 : 8) : at < threshold ? 8 : 16;

    static int ReadDc(ref BitReader bits)
    {
        int prefix = bits.ReadOnes();
        return prefix switch
        {
            0 => bits.Read(1) == 0 ? 0 : bits.ReadSign(1),
            1 => bits.ReadSign(2 + bits.Read(1)),
            2 => bits.ReadSign(4 + bits.Read(2)),
            _ => bits.ReadSign(prefix * 8 - 16 + bits.Read(3)),
        };
    }

    static int ReadAc(ref BitReader bits, int at)
    {
        int prefix = bits.ReadOnes();
        if (at <= 5)
            return prefix <= 3 ? bits.ReadSign(2 + prefix * 4 + bits.Read(2)) : bits.ReadSign(prefix * 8 - 14 + bits.Read(3));
        return prefix switch
        {
            0 => bits.ReadSign(2 + bits.Read(1)),
            1 => bits.ReadSign(4 + bits.Read(2)),
            _ => bits.ReadSign(prefix * 8 - 8 + bits.Read(3)),
        };
    }

    static uint ReadColor(ref BitReader bits)
    {
        int luma = bits.Read(8), blue = (bits.Read(6) << 2) - 128, red = (bits.Read(6) << 2) - 128;
        int r = Math.Clamp(luma + (91881 * red + 32768 >> 16), 0, 255);
        int g = Math.Clamp(luma + (32768 - 22554 * blue - 46802 * red >> 16), 0, 255);
        int b = Math.Clamp(luma + (116130 * blue + 32768 >> 16), 0, 255);
        return (uint)(r << 16 | g << 8 | b);
    }

    /// <summary>两种颜色的点阵。开头 8 位标出哪几行整行都是第一种颜色，其余的行逐点给出。</summary>
    void DrawBitmap(ref BitReader bits, uint one, uint zero)
    {
        int whole = bits.Read(8);
        for (int row = 0; row < TileSize; row++)
        {
            int line = (whole >> 7 - row & 1) == 1 ? 255 : bits.Read(8);
            for (int column = 0; column < TileSize; column++)
                _tile[row * TileSize + column] = (line >> 7 - column & 1) == 1 ? one : zero;
        }
    }

    // ---------------------------------------------------------------- 局部更新

    void DecodePartial(ReadOnlySpan<byte> data, Span<uint> pixels, PixelRegion region)
    {
        if (data.Length < 3) throw Invalid("数据太短");
        int redLimit = Math.Min((int)data[1], Count), blueLimit = Math.Min((int)data[2], Count);
        var bits = new BitReader(data[3..]);
        int columns = Blocks(region.Width), total = columns * Blocks(region.Height);
        for (int i = 0; i < total; i++)
        {
            int x = region.X + i % columns * TileSize, y = region.Y + i / columns * TileSize;
            int index = y / TileSize * _columns + x / TileSize;
            switch (bits.Read(2))
            {
                case 0: // 没有变化
                    break;
                case 1:
                    DecodeRefinement(ref bits, index, redLimit, blueLimit);
                    PutTile(_tile, pixels, x, y, region);
                    break;
                case 2: // 整块更新时照抄的，来源变清晰后再抄一次
                    var state = _tiles[index];
                    if (state.Source >= 0 && state.Source < _tiles.Length && _tiles[state.Source].Update == state.Update)
                        CopyTile(pixels, state.SourceX, state.SourceY, x, y, region);
                    break;
                case 3:
                    LoadCached(bits.Read(1) == 1 ? _cacheLoaded + 1 : bits.Read(16));
                    PutTile(_tile, pixels, x, y, region);
                    break;
            }
        }
        if (bits.Read(8) != 'm' || bits.Read(8) != 'v' || bits.Read(8) != 's') throw Invalid("结尾不对");
    }

    /// <summary>在整块更新的系数上补细节。整块更新的内容保持不变，后面的局部更新仍以它为准。</summary>
    void DecodeRefinement(ref BitReader bits, int index, int redLimit, int blueLimit)
    {
        var state = _tiles[index];
        if (!state.HasBaseline) throw Invalid("局部更新缺少整块内容");
        var baseline = _baseline.AsSpan(index * Count, Count);
        Array.Clear(_luma);
        Array.Clear(_blue);
        Array.Clear(_red);

        _luma[0] = baseline[0];
        int last = bits.Read(6);
        for (int at = 1; at <= last; at++)
        {
            int from = baseline[at];
            bool fine = state.Threshold >= 15 && at < state.Threshold;
            if (from == 0) _luma[at] = fine ? ReadUnit(ref bits) : (sbyte)ReadDc(ref bits);
            else
            {
                int delta = bits.Read(fine ? 1 : at < state.Threshold || state.Threshold >= 15 ? 3 : 4);
                _luma[at] = (sbyte)(from > 0 ? from + delta : from - delta);
            }
        }
        _red[0] = ReadChromaDc(ref bits, state.Red);
        ReadChroma(ref bits, _red, redLimit);
        _blue[0] = ReadChromaDc(ref bits, state.Blue);
        ReadChroma(ref bits, _blue, blueLimit);
        Render(_tile);

        _cache ??= new sbyte[CacheSize * CacheEntry];
        if (++_cacheWritten == CacheSize) (_cacheWritten, _cacheWrapped) = (1, true);
        var entry = _cache.AsSpan(_cacheWritten * CacheEntry, CacheEntry);
        for (int i = 0; i < Count; i++) entry[i] = (sbyte)_luma[i];
        for (int i = 0; i < CachedRed; i++) entry[Count + i] = (sbyte)_red[i];
        for (int i = 0; i < CachedBlue; i++) entry[Count + CachedRed + i] = (sbyte)_blue[i];
    }

    static int ReadUnit(ref BitReader bits) => bits.Read(1) == 0 ? 0 : bits.ReadSign(1);

    static int ReadChromaDc(ref BitReader bits, int from)
    {
        if (from == 0) return ReadUnit(ref bits);
        int delta = bits.Read(1);
        return (sbyte)(from > 0 ? from + delta : from - delta);
    }

    /// <summary>色度的其余系数，编码方式和 JPEG 相同。</summary>
    static void ReadChroma(ref BitReader bits, int[] plane, int limit)
    {
        for (int at = 0; at < limit; at++)
        {
            int symbol = ChromaTable.Read(ref bits), skip = symbol >> 4, size = symbol & 15;
            if (size == 0)
            {
                if (skip != 15) return;
                at += 15;
                continue;
            }
            at += skip;
            int value = bits.Read(size);
            if (value < 1 << size - 1) value -= (1 << size) - 1;
            plane[Math.Min(at + 1, Count - 1)] = value;
        }
    }

    void LoadCached(int slot)
    {
        if (_cache is null || slot < 1 || slot >= CacheSize || (!_cacheWrapped && slot > _cacheWritten)) throw Invalid("缓存编号越界");
        _cacheLoaded = slot;
        var entry = _cache.AsSpan(slot * CacheEntry, CacheEntry);
        Array.Clear(_blue);
        Array.Clear(_red);
        for (int i = 0; i < Count; i++) _luma[i] = entry[i];
        for (int i = 0; i < CachedRed; i++) _red[i] = entry[Count + i];
        for (int i = 0; i < CachedBlue; i++) _blue[i] = entry[Count + CachedRed + i];
        Render(_tile);
    }

    // ---------------------------------------------------------------- 画图块

    /// <summary>三个平面反量化、逆变换，再转成 RGB。</summary>
    void Render(uint[] target)
    {
        Span<float> luma = stackalloc float[Count], blue = stackalloc float[Count], red = stackalloc float[Count];
        bool varied = Transform(_luma, _lumaQuant, luma);
        varied |= Transform(_blue, _chromaQuant, blue);
        varied |= Transform(_red, _chromaQuant, red);
        for (int i = 0; i < Count; i += TileSize)
        {
            var y = ToSamples(luma[i..]) + Vector256.Create(128);
            var cb = ToSamples(blue[i..]);
            var cr = ToSamples(red[i..]);
            var half = Vector256.Create(32768);
            var r = ToByte(y + (cr * 91881 + half >> 16));
            var g = ToByte(y + (half - cb * 22554 - cr * 46802 >> 16));
            var b = ToByte(y + (cb * 116130 + half >> 16));
            var row = (r << 16 | g << 8 | b).AsUInt32();
            if (!varied)
            {
                target.AsSpan().Fill(row[0]);
                return;
            }
            row.CopyTo(target, i);
        }
    }

    /// <summary>以 0 为中心的采样值，范围 -128 到 127。</summary>
    static Vector256<int> ToSamples(ReadOnlySpan<float> row) =>
        Vector256.Min(Vector256.Max(Vector256.ConvertToInt32(Vector256.Floor(Vector256.Create(row[..TileSize]) + Vector256.Create(0.5f))),
            Vector256.Create(-128)), Vector256.Create(127));

    static Vector256<int> ToByte(Vector256<int> value) => Vector256.Min(Vector256.Max(value, Vector256<int>.Zero), Vector256.Create(255));

    /// <summary>逆离散余弦变换。整块只有一个值时返回 false。</summary>
    static bool Transform(int[] coefficients, byte[] quant, Span<float> output)
    {
        Span<float> input = stackalloc float[Count];
        input.Clear();
        int rows = 1, columns = 1;
        bool varied = false;
        for (int i = 1; i < Count; i++)
        {
            if (coefficients[i] == 0) continue;
            int at = Zigzag[i];
            input[at] = coefficients[i] * quant[at];
            rows |= 1 << at / TileSize;
            columns |= 1 << at % TileSize;
            varied = true;
        }
        float dc = coefficients[0] * quant[0];
        if (!varied)
        {
            output.Fill(dc / TileSize);
            return false;
        }
        input[0] = dc;

        // 先按列、再按行；只算有系数的行和列，常见的块大多只有几个低频系数
        for (int y = 0; y < TileSize; y++)
        {
            var column = Vector256<float>.Zero;
            for (int left = rows; left != 0; left &= left - 1)
            {
                int v = BitOperations.TrailingZeroCount(left);
                column += Vector256.Create(input.Slice(v * TileSize, TileSize)) * Waves[v * TileSize + y];
            }
            var line = Vector256<float>.Zero;
            for (int left = columns; left != 0; left &= left - 1)
            {
                int u = BitOperations.TrailingZeroCount(left);
                line += Vector256.Create(Waves.AsSpan(u * TileSize, TileSize)) * column[u];
            }
            line.CopyTo(output[(y * TileSize)..]);
        }
        return true;
    }

    void PutTile(uint[] tile, Span<uint> pixels, int x, int y, PixelRegion region)
    {
        int width = Math.Min(TileSize, region.X + region.Width - x), height = Math.Min(TileSize, region.Y + region.Height - y);
        for (int row = 0; row < height; row++)
            tile.AsSpan(row * TileSize, width).CopyTo(pixels[((y + row) * _width + x)..]);
    }

    void CopyTile(Span<uint> pixels, int fromX, int fromY, int x, int y, PixelRegion region)
    {
        if (fromX < 0 || fromY < 0) throw Invalid("照抄的块越界");
        int width = Math.Min(Math.Min(TileSize, region.X + region.Width - x), _width - fromX);
        int height = Math.Min(Math.Min(TileSize, region.Y + region.Height - y), _height - fromY);
        for (int row = 0; row < height; row++)
            pixels.Slice((fromY + row) * _width + fromX, width).CopyTo(pixels[((y + row) * _width + x)..]);
    }

    // ---------------------------------------------------------------- 表

    static byte[] MakeZigzag()
    {
        var order = new byte[Count];
        int at = 0;
        for (int sum = 0; sum < 2 * TileSize - 1; sum++)
            for (int k = 0; k <= sum; k++)
            {
                int row = sum % 2 == 0 ? sum - k : k, column = sum - row;
                if (row < TileSize && column < TileSize) order[at++] = (byte)(row * TileSize + column);
            }
        return order;
    }

    static float[] MakeWaves()
    {
        var waves = new float[Count];
        for (int u = 0; u < TileSize; u++)
            for (int x = 0; x < TileSize; x++)
                waves[u * TileSize + x] = (float)(Math.Cos((2 * x + 1) * u * Math.PI / 16) * (u == 0 ? Math.Sqrt(0.125) : 0.5));
        return waves;
    }

    /// <summary>JPEG 标准里的亮度交流系数表（T.81 附录 K 表 K.5）。</summary>
    sealed class HuffmanTable
    {
        static ReadOnlySpan<byte> Lengths => [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 125];

        static ReadOnlySpan<byte> Symbols =>
        [
            0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
            0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08, 0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0,
            0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28,
            0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
            0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
            0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
            0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7,
            0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5,
            0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2,
            0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
            0xF9, 0xFA,
        ];

        public int Read(ref BitReader bits)
        {
            int code = 0, first = 0, at = 0;
            foreach (int count in Lengths)
            {
                code = code << 1 | bits.Read(1);
                if (code - first < count) return Symbols[at + code - first];
                at += count;
                first = first + count << 1;
            }
            throw Invalid("霍夫曼编码不对");
        }
    }

    /// <summary>从高位到低位读取。读过头时补 0，最后由结尾标记查出来，不必每次检查。</summary>
    internal ref struct BitReader(ReadOnlySpan<byte> data)
    {
        const int MaxPrefix = 4096;

        readonly ReadOnlySpan<byte> _data = data;
        int _at, _left;
        ulong _bits; // 靠左对齐，有效位数为 _left

        void Fill()
        {
            for (; _left <= 56; _left += 8, _at++)
                if (_at < _data.Length) _bits |= (ulong)_data[_at] << 56 - _left;
        }

        /// <param name="count">1 到 16。</param>
        public int Read(int count)
        {
            if (_left < count) Fill();
            int value = (int)(_bits >> 64 - count);
            _bits <<= count;
            _left -= count;
            return value;
        }

        public int ReadSign(int magnitude) => Read(1) == 1 ? -magnitude : magnitude;

        /// <summary>连续的 1 有几个，并跳过后面的 0。</summary>
        public int ReadOnes()
        {
            for (int total = 0; total < MaxPrefix;)
            {
                if (_left < 16) Fill();
                int ones = Math.Min(BitOperations.LeadingZeroCount(~_bits), _left);
                total += ones;
                if (ones < _left)
                {
                    _bits = _bits << ones << 1;
                    _left -= ones + 1;
                    return total;
                }
                (_bits, _left) = (0, 0);
            }
            throw Invalid("数值过大");
        }
    }
}
