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
        short[] y = new short[4096], cb = new short[4096], cr = new short[4096];
        for (int i = 0; i < 4096; i++)
        {
            uint p = pixel(i % 64, i / 64);
            double r = p & 0xFF, g = p >> 8 & 0xFF, b = p >> 16 & 0xFF, luma = 0.299 * r + 0.587 * g + 0.114 * b;
            y[i] = (short)Math.Round((luma - 128) * 32);
            cb[i] = (short)Math.Round((b - luma) / 1.772 * 32);
            cr[i] = (short)Math.Round((r - luma) / 1.402 * 32);
        }
        return (EncodePlane(y), EncodePlane(cb), EncodePlane(cr));
    }

    static byte[] EncodePlane(short[] plane)
    {
        var output = new short[4096];
        Split(plane, 32, output, 0);
        Split(output[3072..], 16, output, 3072);
        Split(output[3840..], 8, output, 3840);
        for (int i = 0; i < output.Length; i++) output[i] = (short)(output[i] + (1 << Shift - 1) >> Shift);
        for (int i = 4095; i > 4032; i--) output[i] -= output[i - 1];
        return WriteCoefficients(output);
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

        var output = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i]) output[i / 8] |= (byte)(0x80 >> i % 8);
        return output;
    }
}
