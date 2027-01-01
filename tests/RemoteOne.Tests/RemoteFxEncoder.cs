namespace RemoteOne.Tests;

/// <summary>按 MS-RDPRFX 3.1.8 编码一个 64×64 的图块，步骤和解码相反。</summary>
static class RemoteFxEncoder
{
    /// <summary>每个子带的量化值都是 6，也就是右移 5 位。</summary>
    public static byte[] Quant { get; } = [0x66, 0x66, 0x66, 0x66, 0x66];

    const int Shift = 5;

    /// <param name="pixel">内存里依次是 R、G、B、255 的像素。</param>
    public static (byte[] Y, byte[] Cb, byte[] Cr) Encode(Func<int, int, uint> pixel)
    {
        var planes = Transform(pixel);
        return (WriteFirst(planes[0]), WriteFirst(planes[1]), WriteFirst(planes[2]));
    }

    /// <summary>三个平面量化后的系数。</summary>
    /// <param name="extrapolated">用 Windows 的那种小波变换。</param>
    public static short[][] Transform(Func<int, int, uint> pixel, bool extrapolated = false)
    {
        short[] y = new short[4096], cb = new short[4096], cr = new short[4096];
        for (int i = 0; i < 4096; i++)
        {
            uint p = pixel(i % 64, i / 64);
            double r = p & 0xFF, g = p >> 8 & 0xFF, b = p >> 16 & 0xFF, luma = 0.299 * r + 0.587 * g + 0.114 * b;
            y[i] = (short)Math.Round((luma - 128) * 32);
            cb[i] = (short)Math.Round((b - luma) / 1.772 * 32);
            cr[i] = (short)Math.Round((r - luma) / 1.402 * 32);
        }
        return [TransformPlane(y, extrapolated), TransformPlane(cb, extrapolated), TransformPlane(cr, extrapolated)];
    }

    static short[] TransformPlane(short[] plane, bool extrapolated)
    {
        var output = new short[4096];
        if (extrapolated)
        {
            SplitExtrapolated(plane, 33, 31, output, 0);
            SplitExtrapolated(output[3007..], 17, 16, output, 3007);
            SplitExtrapolated(output[3807..], 9, 8, output, 3807);
        }
        else
        {
            Split(plane, 32, output, 0);
            Split(output[3072..], 16, output, 3072);
            Split(output[3840..], 8, output, 3840);
        }
        for (int i = 0; i < output.Length; i++) output[i] = (short)(output[i] + (1 << Shift - 1) >> Shift);
        return output;
    }

    /// <summary>第一次传的内容，省掉每个系数最低的 <paramref name="missing"/> 位。</summary>
    public static byte[] WriteFirst(short[] coefficients, int missing = 0, int lowest = 64)
    {
        var output = new short[4096];
        int start = 4096 - lowest;
        for (int i = 0; i < 4096; i++) output[i] = (short)(i >= start ? coefficients[i] >> missing : coefficients[i] / (1 << missing));
        for (int i = 4095; i > start; i--) output[i] -= output[i - 1];
        return WriteCoefficients(output);
    }

    /// <summary>补上之前省掉的 <paramref name="missing"/> 位，还省掉 <paramref name="still"/> 位。</summary>
    public static (byte[] Sparse, byte[] Bits) WriteUpgrade(short[] coefficients, int missing, int still, int lowest = 64)
    {
        List<bool> sparse = [], bits = [];
        int count = missing - still, parameter = 8, zeros = 0;
        void Zeros()
        {
            for (; zeros >= 1 << (parameter >> 3); parameter = Math.Min(parameter + 4, 80))
            {
                sparse.Add(false);
                zeros -= 1 << (parameter >> 3);
            }
            sparse.Add(true);
            for (int i = (parameter >> 3) - 1; i >= 0; i--) sparse.Add((zeros >> i & 1) != 0);
            parameter = Math.Max(parameter - 6, 0);
            zeros = 0;
        }

        for (int i = 0; i < 4096; i++)
        {
            int value = coefficients[i];
            if (i < 4096 - lowest && value / (1 << missing) == 0)
            {
                int magnitude = Math.Abs(value) >> still;
                if (magnitude == 0)
                {
                    zeros++;
                    continue;
                }
                Zeros();
                sparse.Add(value < 0);
                for (int n = 1; n < magnitude; n++) sparse.Add(false);
                if (magnitude < (1 << count) - 1) sparse.Add(true);
                continue;
            }
            int rest = (i < 4096 - lowest ? Math.Abs(value) : value) >> still & (1 << count) - 1;
            for (int n = count - 1; n >= 0; n--) bits.Add((rest >> n & 1) != 0);
        }
        if (zeros > 0) Zeros();
        return (Pack(sparse), Pack(bits));
    }

    /// <summary>另一种小波变换一层：低频多一两个，依次写出 HL、LH、HH、LL。</summary>
    static void SplitExtrapolated(short[] input, int low, int high, short[] output, int at)
    {
        int size = low + high;
        var columns = new short[size * size];
        for (int x = 0; x < size; x++) SplitLineExtrapolated(input, x, size, low, high, columns, x, x + low * size, size);
        for (int row = 0; row < low; row++)
            SplitLineExtrapolated(columns, row * size, 1, low, high, output, at + high * low * 2 + high * high + row * low, at + row * high, 1);
        for (int row = 0; row < high; row++)
            SplitLineExtrapolated(columns, (low + row) * size, 1, low, high, output, at + high * low + row * low, at + high * low * 2 + row * high, 1);
    }

    static void SplitLineExtrapolated(short[] input, int start, int step, int low, int high, short[] output, int lowAt, int highAt, int outputStep)
    {
        int In(int i) => input[start + i * step];
        int High(int i) => output[highAt + i * outputStep];
        void Low(int i, int value) => output[lowAt + i * outputStep] = (short)value;
        for (int i = 0; i < high; i++) output[highAt + i * outputStep] = (short)(In(i * 2 + 1) - (In(i * 2) + In(i * 2 + 2) >> 1) >> 1);
        Low(0, In(0) + High(0));
        for (int i = 1; i < high; i++) Low(i, In(i * 2) + (High(i - 1) + High(i) >> 1));
        Low(high, In(high * 2) + (low == high + 1 ? High(high - 1) : High(high - 1) >> 1));
        if (low > high + 1) Low(high + 1, 2 * In(low + high - 1) - In(low + high - 2));
    }

    /// <summary>小波变换一层，依次写出 HL、LH、HH、LL。</summary>
    static void Split(short[] input, int half, short[] output, int at)
    {
        int size = half * 2;
        var columns = new short[size * size];
        for (int x = 0; x < size; x++) SplitLine(input, x, size, half, columns, x, x + half * size);
        for (int row = 0; row < half; row++)
        {
            SplitLine(columns, row * size, 1, half, output, at + half * half * 3 + row * half, at + row * half, 1);
            SplitLine(columns, (half + row) * size, 1, half, output, at + half * half + row * half, at + half * half * 2 + row * half, 1);
        }
    }

    static void SplitLine(short[] input, int start, int step, int half, short[] output, int low, int high, int outputStep = 0)
    {
        if (outputStep == 0) outputStep = step;
        int previous = 0;
        for (int n = 0; n < half; n++)
        {
            int even = input[start + n * 2 * step], odd = input[start + (n * 2 + 1) * step];
            int next = n + 1 < half ? input[start + (n * 2 + 2) * step] : even;
            int h = odd - (even + next >> 1) >> 1;
            if (n == 0) previous = h;
            output[high + n * outputStep] = (short)h;
            output[low + n * outputStep] = (short)(even + (previous + h + 1 >> 1));
            previous = h;
        }
    }

    /// <summary>RLGR1 熵编码。</summary>
    public static byte[] WriteCoefficients(ReadOnlySpan<short> values)
    {
        var bits = new List<bool>();
        void Write(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--) bits.Add((value >> i & 1) != 0);
        }

        int run = 8, code = 8;
        void WriteCode(int value)
        {
            int ones = value >> (code >> 3);
            for (int i = 0; i < ones; i++) bits.Add(true);
            bits.Add(false);
            Write(value, code >> 3);
            code = ones switch { 0 => Math.Max(code - 2, 0), 1 => code, _ => Math.Min(code + ones, 80) };
        }

        for (int i = 0; i < values.Length;)
        {
            if (run >> 3 == 0)
            {
                int value = values[i++], both = value >= 0 ? value * 2 : -value * 2 - 1;
                WriteCode(both);
                run = both == 0 ? Math.Min(run + 3, 80) : Math.Max(run - 3, 0);
                continue;
            }
            int zeros = 0;
            while (i < values.Length && values[i] == 0) (zeros, i) = (zeros + 1, i + 1);
            while (zeros >= 1 << (run >> 3))
            {
                bits.Add(false);
                zeros -= 1 << (run >> 3);
                run = Math.Min(run + 4, 80);
            }
            if (i == values.Length && zeros == 0) break;
            // 末尾剩下的 0 不够一整串时，多写一个不会用到的值
            int last = i < values.Length ? values[i++] : 1;
            bits.Add(true);
            Write(zeros, run >> 3);
            bits.Add(last < 0);
            WriteCode(Math.Abs(last) - 1);
            run = Math.Max(run - 6, 0);
        }

        return Pack(bits);
    }

    static byte[] Pack(List<bool> bits)
    {
        var output = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i]) output[i / 8] |= (byte)(0x80 >> i % 8);
        return output;
    }
}
