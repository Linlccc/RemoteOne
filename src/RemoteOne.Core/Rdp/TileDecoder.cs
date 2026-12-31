using System.Numerics;
using System.Runtime.InteropServices;

namespace RemoteOne.Core.Rdp;

/// <summary>解码一个 64×64 的 RemoteFX 图块（MS-RDPRFX 3.1.8）：熵解码、反量化、小波逆变换、颜色转换。</summary>
internal static class TileDecoder
{
    public const int Size = 64;
    const int Count = Size * Size;

    /// <summary>每个子带的起点和大小，顺序为 HL1、LH1、HH1、HL2、LH2、HH2、HL3、LH3、HH3、LL3。</summary>
    static readonly (int Start, int Length)[] Bands =
        [(0, 1024), (1024, 1024), (2048, 1024), (3072, 256), (3328, 256), (3584, 256), (3840, 64), (3904, 64), (3968, 64), (4032, 64)];

    /// <summary>量化表里各子带所在的半字节，顺序同 <see cref="Bands"/>。表里依次是 LL3、HL3、LH3、HH3、HL2、LH2、HH2、HL1、LH1、HH1。</summary>
    static ReadOnlySpan<byte> QuantAt => [7, 8, 9, 4, 5, 6, 1, 2, 3, 0];

    public const int QuantSize = 5;

    /// <param name="pixels">64×64 个像素，内存里依次是 R、G、B、255。</param>
    public static void Decode(
        ReadOnlySpan<byte> y, ReadOnlySpan<byte> cb, ReadOnlySpan<byte> cr,
        ReadOnlySpan<byte> yQuant, ReadOnlySpan<byte> cbQuant, ReadOnlySpan<byte> crQuant, Span<uint> pixels)
    {
        Span<short> luma = stackalloc short[Count], blue = stackalloc short[Count], red = stackalloc short[Count];
        DecodePlane(y, yQuant, luma);
        DecodePlane(cb, cbQuant, blue);
        DecodePlane(cr, crQuant, red);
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

    static void DecodePlane(ReadOnlySpan<byte> data, ReadOnlySpan<byte> quant, Span<short> plane)
    {
        ReadCoefficients(data, plane);
        var lowest = plane[Bands[^1].Start..];
        for (int i = 1; i < lowest.Length; i++) lowest[i] += lowest[i - 1];
        for (int i = 0; i < Bands.Length; i++)
        {
            int at = QuantAt[i], shift = (quant[at >> 1] >> ((at & 1) * 4) & 15) - 1;
            if (shift <= 0) continue;
            foreach (ref short value in plane.Slice(Bands[i].Start, Bands[i].Length)) value <<= shift;
        }
        Span<short> temp = stackalloc short[Count];
        Combine(plane[3840..], temp, 8);
        Combine(plane[3072..], temp, 16);
        Combine(plane, temp, 32);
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

    static Vector<short> Load(ReadOnlySpan<short> source, int at) => MemoryMarshal.Read<Vector<short>>(MemoryMarshal.AsBytes(source[at..]));

    // 不会溢出的平均值
    static Vector<short> Ceiling(Vector<short> a, Vector<short> b) => (a | b) - Half(a ^ b);
    static Vector<short> Floor(Vector<short> a, Vector<short> b) => (a & b) + Half(a ^ b);
    static Vector<short> Half(Vector<short> value) => Vector.ShiftRightArithmetic(value, 1);
}
