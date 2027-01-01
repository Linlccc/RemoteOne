using System.Numerics;
using System.Runtime.InteropServices;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// 一个 64×64 的 RemoteFX 图块。服务器可以先传个大概再补细节，也可以只传和上次的差别，
/// 所以要留着解码后的系数，直到表面被删除。
/// </summary>
internal sealed class TileState
{
    /// <summary>亮度、蓝色差、红色差各 4096 个系数，还没有反量化。</summary>
    public short[] Coefficients { get; } = new short[TileDecoder.Count * 3];
    /// <summary>第一次收到的值的正负号，补细节时要用。</summary>
    public sbyte[] Signs { get; } = new sbyte[TileDecoder.Count * 3];
    /// <summary>三个平面的量化表。</summary>
    public byte[] Quant { get; } = new byte[TileDecoder.QuantSize * 3];
    /// <summary>三个平面还差多少位细节，格式和量化表一样。</summary>
    public byte[] Missing { get; } = new byte[TileDecoder.QuantSize * 3];
    public bool Extrapolated { get; set; }
}

/// <summary>解码 RemoteFX 图块（MS-RDPRFX 3.1.8、MS-RDPEGFX 3.3.8.2）：熵解码、反量化、小波逆变换、颜色转换。</summary>
internal static class TileDecoder
{
    public const int Size = 64, Count = Size * Size, QuantSize = 5;

    /// <summary>每个子带的大小，顺序为 HL1、LH1、HH1、HL2、LH2、HH2、HL3、LH3、HH3、LL3。</summary>
    static ReadOnlySpan<short> Bands => [1024, 1024, 1024, 256, 256, 256, 64, 64, 64, 64];

    /// <summary>另一种小波变换（reduce-extrapolate）低频比高频多一两个，子带大小不同。Windows 用的是它。</summary>
    static ReadOnlySpan<short> ExtrapolatedBands => [1023, 1023, 961, 272, 272, 256, 72, 72, 64, 81];

    /// <summary>量化表里各子带所在的半字节，顺序同 <see cref="Bands"/>。表里依次是 LL3、HL3、LH3、HH3、HL2、LH2、HH2、HL1、LH1、HH1。</summary>
    static ReadOnlySpan<byte> QuantAt => [7, 8, 9, 4, 5, 6, 1, 2, 3, 0];

    static int QuantOf(ReadOnlySpan<byte> table, int band) => table[QuantAt[band] >> 1] >> ((QuantAt[band] & 1) * 4) & 15;

    static ReadOnlySpan<short> BandsOf(TileState tile) => tile.Extrapolated ? ExtrapolatedBands : Bands;

    /// <summary>读取图块第一次传来的内容。</summary>
    /// <param name="plane">0 亮度，1 蓝色差，2 红色差。</param>
    /// <param name="difference">内容是和这个位置上次的差别。</param>
    public static void ReadFirst(TileState tile, int plane, ReadOnlySpan<byte> data, bool difference)
    {
        Span<short> values = stackalloc short[Count];
        ReadCoefficients(data, values);
        var bands = BandsOf(tile);
        var missing = tile.Missing.AsSpan(plane * QuantSize, QuantSize);
        var lowest = values[^bands[^1]..];
        for (int i = 1; i < lowest.Length; i++) lowest[i] += lowest[i - 1];
        for (int band = 0, at = 0; band < bands.Length; at += bands[band++]) ShiftLeft(values.Slice(at, bands[band]), QuantOf(missing, band));

        var signs = tile.Signs.AsSpan(plane * Count, Count);
        for (int i = 0; i < Count; i++) signs[i] = (sbyte)Math.Sign(values[i]);
        var coefficients = tile.Coefficients.AsSpan(plane * Count, Count);
        if (difference)
            for (int i = 0; i < Count; i++) coefficients[i] += values[i];
        else values.CopyTo(coefficients);
    }

    /// <summary>
    /// 补上几位细节：原来是 0 的系数在 <paramref name="sparse"/> 里，其余的逐位放在 <paramref name="bits"/> 里。
    /// </summary>
    /// <param name="missing">补完后还差多少位。</param>
    public static void ReadUpgrade(TileState tile, int plane, ReadOnlySpan<byte> sparse, ReadOnlySpan<byte> bits, ReadOnlySpan<byte> missing)
    {
        var coefficients = tile.Coefficients.AsSpan(plane * Count, Count);
        var signs = tile.Signs.AsSpan(plane * Count, Count);
        var before = tile.Missing.AsSpan(plane * QuantSize, QuantSize);
        var bands = BandsOf(tile);
        var zeros = new SparseReader(sparse);
        var magnitudes = new BitReader(bits);
        for (int band = 0, at = 0; band < bands.Length; at += bands[band++])
        {
            int shift = QuantOf(missing, band), count = QuantOf(before, band) - shift;
            if (count <= 0) continue;
            bool lowest = band == bands.Length - 1;
            for (int i = at; i < at + bands[band]; i++)
            {
                int value;
                if (lowest) value = magnitudes.Read(count);
                else if (signs[i] != 0) value = signs[i] * magnitudes.Read(count);
                else signs[i] = (sbyte)Math.Sign(value = zeros.Read(count));
                coefficients[i] += (short)(value << shift);
            }
        }
        missing.CopyTo(before);
    }

    /// <summary>补细节时用的编码（SRL）：一串 0，然后是一个非 0 的值。读过头时得到 0。</summary>
    ref struct SparseReader(ReadOnlySpan<byte> data)
    {
        BitReader _bits = new(data);
        int _parameter = 8, _zeros;
        bool _valueNext;

        public int Read(int count)
        {
            while (true)
            {
                if (_zeros > 0)
                {
                    _zeros--;
                    return 0;
                }
                if (_valueNext)
                {
                    _valueNext = false;
                    bool negative = _bits.Read(1) != 0;
                    int value = 1;
                    for (int max = (1 << count) - 1; value < max && _bits.Remaining > 0 && _bits.Read(1) == 0;) value++;
                    return negative ? -value : value;
                }
                if (_bits.Remaining == 0) return 0;
                if (_bits.Read(1) == 0)
                {
                    _zeros = 1 << (_parameter >> 3);
                    _parameter = Math.Min(_parameter + 4, 80);
                }
                else
                {
                    _zeros = _bits.Read(_parameter >> 3);
                    _parameter = Math.Max(_parameter - 6, 0);
                    _valueNext = true;
                }
            }
        }
    }

    /// <param name="pixels">64×64 个像素，内存里依次是 R、G、B、255。</param>
    public static void Render(TileState tile, Span<uint> pixels)
    {
        Span<short> luma = stackalloc short[Count], blue = stackalloc short[Count], red = stackalloc short[Count];
        RenderPlane(tile, 0, luma);
        RenderPlane(tile, 1, blue);
        RenderPlane(tile, 2, red);
        for (int i = 0; i < Count; i++)
        {
            // 数值带 5 位小数，亮度以 128 为中心；系数是乘以 65536 后的整数，最后加半个单位四舍五入
            long l = ((long)(luma[i] + 4096) << 16) + (1 << 20);
            int r = (int)(l + red[i] * 91_916L >> 21);
            int g = (int)(l - blue[i] * 22_527L - red[i] * 46_819L >> 21);
            int b = (int)(l + blue[i] * 115_992L >> 21);
            pixels[i] = 0xFF000000u | (uint)Math.Clamp(b, 0, 255) << 16 | (uint)Math.Clamp(g, 0, 255) << 8 | (uint)Math.Clamp(r, 0, 255);
        }
    }

    static void RenderPlane(TileState tile, int index, Span<short> plane)
    {
        tile.Coefficients.AsSpan(index * Count, Count).CopyTo(plane);
        var quant = tile.Quant.AsSpan(index * QuantSize, QuantSize);
        var bands = BandsOf(tile);
        for (int band = 0, at = 0; band < bands.Length; at += bands[band++]) ShiftLeft(plane.Slice(at, bands[band]), QuantOf(quant, band) - 1);

        Span<short> temp = stackalloc short[Count];
        if (tile.Extrapolated)
        {
            CombineExtrapolated(plane[3807..], temp, 9, 8);
            CombineExtrapolated(plane[3007..], temp, 17, 16);
            CombineExtrapolated(plane, temp, 33, 31);
        }
        else
        {
            Combine(plane[3840..], temp, 8);
            Combine(plane[3072..], temp, 16);
            Combine(plane, temp, 32);
        }
    }

    static void ShiftLeft(Span<short> values, int shift)
    {
        if (shift <= 0) return;
        foreach (ref short value in values) value <<= shift;
    }

    /// <summary>RLGR1 熵解码。数据提前结束时剩下的系数是 0。</summary>
    internal static void ReadCoefficients(ReadOnlySpan<byte> data, Span<short> output)
    {
        const int MaxParameter = 80;
        output.Clear();
        var bits = new BitReader(data);
        int runParameter = 8, codeParameter = 8, at = 0;
        while (bits.Remaining > 0 && at < output.Length)
        {
            if (runParameter >> 3 != 0) // 先是一串 0，然后是一个非 0 的值
            {
                int run = 0;
                for (int zeros = bits.Count(0); zeros > 0; zeros--)
                {
                    run += 1 << (runParameter >> 3);
                    runParameter = Math.Min(runParameter + 4, MaxParameter);
                }
                bits.Skip(1);
                run += bits.Read(runParameter >> 3);
                bool negative = bits.Read(1) != 0;
                int magnitude = ReadCode(ref bits, ref codeParameter) + 1;
                runParameter = Math.Max(runParameter - 6, 0);
                if (bits.Overrun || run >= output.Length - at) return;
                at += run;
                output[at++] = (short)(negative ? -magnitude : magnitude);
            }
            else
            {
                int code = ReadCode(ref bits, ref codeParameter);
                if (bits.Overrun) return;
                runParameter = code == 0 ? Math.Min(runParameter + 3, MaxParameter) : Math.Max(runParameter - 3, 0);
                output[at++] = (short)((code & 1) != 0 ? -(code + 1 >> 1) : code >> 1);
            }
        }
    }

    static int ReadCode(ref BitReader bits, ref int parameter)
    {
        int ones = bits.Count(1);
        bits.Skip(1);
        int code = ones << (parameter >> 3) | bits.Read(parameter >> 3);
        if (ones == 0) parameter = Math.Max(parameter - 2, 0);
        else if (ones > 1) parameter = Math.Min(parameter + ones, 80);
        return code;
    }

    /// <summary>把 HL、LH、HH、LL 四个边长为 <paramref name="half"/> 的子带合成边长两倍的一块，写回原处。</summary>
    static void Combine(Span<short> block, Span<short> temp, int half)
    {
        int area = half * half, width = half * 2;
        for (int row = 0; row < half; row++)
        {
            int at = row * half;
            CombineRow(block.Slice(area * 3 + at, half), block.Slice(at, half), temp.Slice(row * width, width));
            CombineRow(block.Slice(area + at, half), block.Slice(area * 2 + at, half), temp.Slice((half + row) * width, width));
        }

        // 纵向：同样的公式，一次处理一整行，便于用向量指令
        for (int x = 0; x < width; x += Vector<short>.Count)
        {
            (Load(temp, x) - Load(temp, half * width + x)).CopyTo(block[x..]);
            for (int row = 1; row < half; row++)
            {
                var previous = Load(temp, (half + row - 1) * width + x);
                var even = Load(temp, row * width + x) - Ceiling(previous, Load(temp, (half + row) * width + x));
                even.CopyTo(block[(row * 2 * width + x)..]);
                ((previous << 1) + Floor(Load(block, (row - 1) * 2 * width + x), even)).CopyTo(block[((row * 2 - 1) * width + x)..]);
            }
            ((Load(temp, (width - 1) * width + x) << 1) + Load(block, (width - 2) * width + x)).CopyTo(block[((width - 1) * width + x)..]);
        }
    }

    static void CombineRow(ReadOnlySpan<short> low, ReadOnlySpan<short> high, Span<short> row)
    {
        int last = low.Length - 1;
        row[0] = (short)(low[0] - high[0]);
        for (int i = 1; i <= last; i++)
        {
            row[i * 2] = (short)(low[i] - (high[i - 1] + high[i] + 1 >> 1));
            row[i * 2 - 1] = (short)((high[i - 1] << 1) + (row[i * 2 - 2] + row[i * 2] >> 1));
        }
        row[last * 2 + 1] = (short)((high[last] << 1) + row[last * 2]);
    }

    /// <summary>
    /// 另一种小波变换的逆变换（MS-RDPEGFX 3.3.8.2.3）：低频有 <paramref name="low"/> 个，高频有 <paramref name="high"/> 个，结果放回原处。
    /// </summary>
    static void CombineExtrapolated(Span<short> block, Span<short> temp, int low, int high)
    {
        int width = low + high, lh = high * low, hh = lh * 2, ll = hh + high * high;
        for (int row = 0; row < low; row++)
            CombineExtrapolatedRow(block.Slice(ll + row * low, low), block.Slice(row * high, high), temp.Slice(row * width, width));
        for (int row = 0; row < high; row++)
            CombineExtrapolatedRow(block.Slice(lh + row * low, low), block.Slice(hh + row * high, high), temp.Slice((low + row) * width, width));

        for (int x = 0; x < width; x += Vector<short>.Count)
        {
            x = Math.Min(x, width - Vector<short>.Count); // 宽度不是整倍数，最后一段往回退，重复算几列
            var previous = Load(temp, low * width + x);
            var even = Load(temp, x) - previous;
            even.CopyTo(block[x..]);
            for (int row = 1; row <= high; row++)
            {
                var next = row < high ? Load(temp, (low + row) * width + x) : low == high + 1 ? previous : Vector<short>.Zero;
                var below = Load(temp, row * width + x) - Floor(previous, next);
                below.CopyTo(block[(row * 2 * width + x)..]);
                ((previous << 1) + Floor(even, below)).CopyTo(block[((row * 2 - 1) * width + x)..]);
                (previous, even) = (next, below);
            }
            if (low > high + 1) Floor(even, Load(temp, (low - 1) * width + x)).CopyTo(block[((width - 1) * width + x)..]);
        }
    }

    static void CombineExtrapolatedRow(ReadOnlySpan<short> low, ReadOnlySpan<short> high, Span<short> row)
    {
        row[0] = (short)(low[0] - high[0]);
        for (int i = 1; i <= high.Length; i++)
        {
            int previous = high[i - 1], next = i < high.Length ? high[i] : low.Length == high.Length + 1 ? previous : 0;
            row[i * 2] = (short)(low[i] - (previous + next >> 1));
            row[i * 2 - 1] = (short)((previous << 1) + (row[i * 2 - 2] + row[i * 2] >> 1));
        }
        if (low.Length > high.Length + 1) row[^1] = (short)(row[^2] + low[^1] >> 1);
    }

    static Vector<short> Load(ReadOnlySpan<short> source, int at) => MemoryMarshal.Read<Vector<short>>(MemoryMarshal.AsBytes(source[at..]));

    // 不会溢出的平均值
    static Vector<short> Ceiling(Vector<short> a, Vector<short> b) => (a | b) - Half(a ^ b);
    static Vector<short> Floor(Vector<short> a, Vector<short> b) => (a & b) + Half(a ^ b);
    static Vector<short> Half(Vector<short> value) => Vector.ShiftRightArithmetic(value, 1);
}
