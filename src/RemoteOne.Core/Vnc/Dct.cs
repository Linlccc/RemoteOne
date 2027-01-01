using System.Numerics;
using System.Runtime.Intrinsics;

namespace RemoteOne.Core.Vnc;

/// <summary>8×8 的逆离散余弦变换，JPEG 和苹果的自适应编码都用它。</summary>
internal static class Dct
{
    public const int Size = 8, Count = Size * Size;

    /// <summary>第 i 个系数在块里的位置（按行）。</summary>
    public static readonly byte[] Zigzag = MakeZigzag();

    /// <summary>每行是一个频率，已经乘好系数。</summary>
    static readonly float[] Waves = MakeWaves();

    /// <summary>
    /// 先按列、再按行；只算有系数的行和列，常见的块大多只有几个低频系数。
    /// <paramref name="rows"/> 和 <paramref name="columns"/> 的每一位表示那一行、列有没有系数。
    /// </summary>
    public static void Inverse(ReadOnlySpan<float> input, int rows, int columns, Span<float> output)
    {
        for (int y = 0; y < Size; y++)
        {
            var column = Vector256<float>.Zero;
            for (int left = rows; left != 0; left &= left - 1)
            {
                int v = BitOperations.TrailingZeroCount(left);
                column += Vector256.Create(input.Slice(v * Size, Size)) * Waves[v * Size + y];
            }
            var line = Vector256<float>.Zero;
            for (int left = columns; left != 0; left &= left - 1)
            {
                int u = BitOperations.TrailingZeroCount(left);
                line += Vector256.Create(Waves.AsSpan(u * Size, Size)) * column[u];
            }
            line.CopyTo(output[(y * Size)..]);
        }
    }

    static byte[] MakeZigzag()
    {
        var order = new byte[Count];
        int at = 0;
        for (int sum = 0; sum < 2 * Size - 1; sum++)
            for (int k = 0; k <= sum; k++)
            {
                int row = sum % 2 == 0 ? sum - k : k, column = sum - row;
                if (row < Size && column < Size) order[at++] = (byte)(row * Size + column);
            }
        return order;
    }

    static float[] MakeWaves()
    {
        var waves = new float[Count];
        for (int u = 0; u < Size; u++)
            for (int x = 0; x < Size; x++)
                waves[u * Size + x] = (float)(Math.Cos((2 * x + 1) * u * Math.PI / 16) * (u == 0 ? Math.Sqrt(0.125) : 0.5));
        return waves;
    }
}
