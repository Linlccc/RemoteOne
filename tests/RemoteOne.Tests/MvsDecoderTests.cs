using System.Buffers.Binary;
using System.Runtime.InteropServices;
using RemoteOne.Core;
using RemoteOne.Core.Vnc;

namespace RemoteOne.Tests;

/// <summary>苹果自适应编码。数据按逆向资料里的格式手工拼出。</summary>
public sealed class MvsDecoderTests : IDisposable
{
    const uint White = 0xFFFFFF, Red = 0xFF0000;
    readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(20));

    public void Dispose() => _stop.Dispose();

    /// <summary>用 0 和 1 组成的文字拼数据，空格忽略。</summary>
    static byte[] Bits(params string[] parts)
    {
        string all = string.Concat(parts).Replace(" ", "");
        all = all.PadRight((all.Length + 7) / 8 * 8, '0');
        return [.. Enumerable.Range(0, all.Length / 8).Select(i => Convert.ToByte(all.Substring(i * 8, 8), 2))];
    }

    static string Number(int value, int bits) => Convert.ToString(value, 2).PadLeft(bits, '0');
    static string End(string text) => string.Concat(text.Select(c => Number(c, 8)));
    static string Kinds(params int[] kinds) => "0" + string.Concat(kinds.Select(k => Number(k, 3) + "0")) + End("m");

    static byte[] Full(string kinds, string body, byte low = 10, byte high = 20)
    {
        byte[] head = Bits(kinds);
        return [0, low, high, 0, 0, (byte)(6 + head.Length), .. head, .. Bits(body)];
    }

    static byte[] Partial(string body, byte red = 0, byte blue = 0) => [1, red, blue, .. Bits(body)];

    /// <summary>量化表全是同一个值。</summary>
    static byte[] Quant(byte value) => [2, .. Enumerable.Repeat(value, 128)];

    /// <summary>YCbCr 各 8、6、6 位；这一个换算出来接近纯红。</summary>
    const string RedColor = "01001100 010101 111111";

    sealed class Screen(int width, int height)
    {
        public readonly MvsDecoder Decoder = new();
        public readonly uint[] Pixels = new uint[width * height];

        public void Show(byte[] data) => Decoder.Decode(data, Pixels, width, height, 0, 0, width, height);
        public uint At(int x, int y) => Pixels[y * width + x];
        public uint[] Tile(int x) => [.. Enumerable.Range(0, 64).Select(i => At(x + i % 8, i / 8))];
    }

    static uint Gray(int value) => (uint)(value << 16 | value << 8 | value);

    [Fact]
    public void Simple_tiles_and_copies()
    {
        var screen = new Screen(20, 13); // 3 × 2 块，右边和下边的块不完整
        // 白、纯色、同左 / 同上、黑白点阵、两色点阵
        screen.Show(Full(Kinds(0, 4, 1, 2, 3, 4),
            "0 0" + RedColor
            + "01111111 10000001"
            + "1 0" + RedColor + "11111111 100000 100000" + "11110111 01111111" + End("m")));
        Assert.Equal(White, screen.At(0, 0));
        uint red = screen.At(8, 0);
        Assert.True((red >> 16) > 230 && (red & 0xFF00) < 0x1000, $"{red:X}");
        Assert.Equal(red, screen.At(19, 7));
        Assert.Equal(White, screen.At(0, 12));
        Assert.Equal((White, 0u, White, White), (screen.At(8, 8), screen.At(9, 8), screen.At(15, 8), screen.At(9, 9)));
        Assert.Equal((red, White, red), (screen.At(16, 8), screen.At(16, 12), screen.At(17, 12)));
    }

    [Fact]
    public void Long_runs_cover_the_screen()
    {
        const int columns = 200, rows = 100, total = columns * rows, extra = total - 17;
        var screen = new Screen(columns * 8, rows * 8);
        string run = "1 1111 1" + Number(extra & 127, 7) + "1" + Number(extra >> 7 & 127, 7) + Number(extra >> 14, 8);
        screen.Show(Full("0 000" + run + End("m"), End("m")));
        Assert.All(screen.Pixels, p => Assert.Equal(White, p));
    }

    [Fact]
    public void Dct_tile_matches_the_direct_formula()
    {
        var screen = new Screen(24, 8);
        screen.Show(Quant(4));
        // 直流 -8（差值 +8）；1 号 +8、跳过 3 个、5 号 -(2+4+1)×8、6 号 (2+1)×8，结束。第二块重复，第三块接着上一块的直流再减 8
        const string dc = "1110 000 0";
        screen.Show(Full(Kinds(5, 5, 5),
            "0 1 0" + dc + "0 10" + "0 01 1 00" + "1 10 01 1" + "1 0 1 0" + "0 01 0"
            + "1"
            + "0 1 0" + dc + "0 01 0" + End("m")));
        (int Row, int Column, int Value)[] coefficients = [(0, 0, -8), (0, 1, 8), (0, 2, -56), (0, 3, 24)];
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
            {
                double sum = coefficients.Sum(c => c.Value * 4 * Wave(c.Row, y) * Wave(c.Column, x));
                Assert.Equal(Gray((int)Math.Clamp(Math.Floor(sum + 128.5), 0, 255)), screen.At(x, y));
                Assert.Equal(screen.At(x, y), screen.At(x + 8, y));
                Assert.Equal(Gray(120), screen.At(x + 16, y));
            }

        static double Wave(int u, int x) => Math.Cos((2 * x + 1) * u * Math.PI / 16) * (u == 0 ? Math.Sqrt(0.125) : 0.5);
    }

    [Fact]
    public void Color_is_predicted_from_the_previous_tile()
    {
        var screen = new Screen(16, 8);
        screen.Show(Quant(16));
        // Cb 0、Cr 差值 -8 即 +16；第二块沿用同样的颜色
        screen.Show(Full(Kinds(5, 5), "0 0 0" + "00" + "1110 000 1" + "00" + "0 01 0" + "0 1 0" + "00" + "0 01 0" + End("m")));
        Assert.Equal((128 + 45u, 128u), (screen.At(0, 0) >> 16, screen.At(0, 0) & 255)); // 16×16/8 = 32，乘 1.402
        Assert.Equal(screen.At(0, 0), screen.At(15, 7));
    }

    [Fact]
    public void Partial_update_refines_and_fills_the_cache()
    {
        var screen = new Screen(32, 8);
        screen.Show(Quant(4));
        // 亮度直流 +8（132），1 号系数 8；第二块同左；第三、四块白色
        screen.Show(Full(Kinds(5, 1, 0, 0), "0 1 0" + "1110 000 1" + "0 10" + "0 01 0" + End("m")));
        uint[] coarse = screen.Tile(0);
        Assert.Equal(coarse, screen.Tile(8));

        // 第一块 1 号系数 +5；第二块再抄一次；第三块不变；第四块用刚存进缓存的 1 号
        const string refined = "01 000001 101 0 0";
        screen.Show(Partial(refined + "10" + "00" + "11 0" + Number(1, 16) + End("mvs")));
        uint[] fine = screen.Tile(0);
        Assert.NotEqual(coarse, fine);
        Assert.Equal(fine, screen.Tile(8));
        Assert.All(screen.Tile(16), p => Assert.Equal(White, p));
        Assert.Equal(fine, screen.Tile(24));

        // 仍以整块更新为准：同样的数据得到同样的结果。第三块取缓存里的下一个（2 号）
        screen.Show(Partial(refined + "00" + "11 1" + "00" + End("mvs")));
        Assert.Equal(fine, screen.Tile(0));
        Assert.Equal(fine, screen.Tile(16));

        // 整块更新也能用缓存：先按编号，再取下一个。DCT 块的直流分量隔着缓存块仍接着上一个 DCT 块算
        screen.Show(Full(Kinds(5, 6, 7, 5), "0 1 0" + "1110 000 0" + "0 01 0" + Number(1, 16) + "0 1 0" + "1110 000 0" + "0 01 0" + End("m")));
        Assert.All(screen.Tile(0), p => Assert.Equal(Gray(124), p));
        Assert.Equal(fine, screen.Tile(8));
        Assert.Equal(fine, screen.Tile(16));
        Assert.All(screen.Tile(24), p => Assert.Equal(Gray(120), p));
    }

    [Fact]
    public void Partial_update_decodes_color_detail()
    {
        var screen = new Screen(8, 8);
        screen.Show(Quant(8));
        screen.Show(Full(Kinds(5), "0 1 0" + "00" + "0 01 0" + End("m")));
        // 亮度不变；Cr 直流 0，1 号系数 = 3（符号 0x02 的编码是 01）；Cb 直流 +1，没有其他系数（结束符 1010）
        screen.Show(Partial("01 000000" + "0 01 11 1010" + "1 0 1010" + End("mvs"), red: 14, blue: 19));
        Assert.True(screen.At(0, 0) >> 16 > 128 && screen.At(7, 0) >> 16 < 128, $"{screen.At(0, 0):X} {screen.At(7, 0):X}");
        Assert.Equal(screen.At(0, 0), screen.At(0, 7)); // 只有水平方向变化
        Assert.Equal(130u, screen.At(0, 0) & 255);
    }

    [Fact]
    public void Damaged_data_never_escapes_as_another_error()
    {
        var random = new Random(1);
        byte[] full = Full(Kinds(5, 1, 0, 4), "0 1 0" + "1110 000 1" + "0 10" + "0 01 0" + "0 0" + RedColor + End("m"));
        byte[] partial = Partial("01 000001 101 0 0" + "10" + "00" + "11 0" + Number(1, 16) + End("mvs"));
        int failed = 0;
        for (int i = 0; i < 20000; i++)
        {
            var screen = new Screen(32, 8);
            screen.Show(Quant(4));
            screen.Show(full);
            byte[] data = [.. i % 2 == 0 ? full : partial];
            for (int n = random.Next(1, 4); n > 0; n--) data[random.Next(data.Length)] = (byte)random.Next(256);
            if (i % 5 == 0) data = data[..random.Next(data.Length)];
            try { screen.Show(data); }
            catch (RemoteSessionException) { failed++; }
        }
        Assert.InRange(failed, 5000, 20000);
    }

    [Theory]
    [InlineData("003.889", true)]
    [InlineData("003.008", false)]
    public async Task Offered_to_a_mac_only(string version, bool expected)
    {
        using var server = new FakeVncServer { Version = version };
        var session = new VncSession("127.0.0.1", server.Port, new("", ""));
        var run = session.RunAsync(_stop.Token);
        int[] encodings = server.Encodings.Take(_stop.Token);
        Assert.Equal(expected, encodings.Contains(1011));
        if (expected) Assert.Equal(1011, encodings[0]);
        await _stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Asks_again_when_the_mac_stops_sending()
    {
        using var server = new FakeVncServer { Version = "003.889" };
        var session = new VncSession("127.0.0.1", server.Port, new("", ""));
        var run = session.RunAsync(_stop.Token);
        Assert.False(server.UpdateRequests.Take(_stop.Token));
        Assert.True(server.Pushes.Take(_stop.Token));
        Assert.True(server.UpdateRequests.Take(_stop.Token));
        Assert.True(server.Pushes.Take(_stop.Token));
        await _stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Falls_back_to_other_encodings_when_data_is_not_understood()
    {
        using var server = new FakeVncServer { Version = "003.889", Width = 16, Height = 8 };
        var session = new VncSession("127.0.0.1", server.Port, new("", ""));
        var frames = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        session.EventRaised += e => { if (e is FrameUpdated) frames.Writer.TryWrite(true); };
        var run = session.RunAsync(_stop.Token);
        Assert.Equal(1011, server.Encodings.Take(_stop.Token)[0]);
        Assert.False(server.UpdateRequests.Take(_stop.Token));
        Assert.True(server.Pushes.Take(_stop.Token));

        await server.SendRawAsync([4, 7, 20, 0, 0, 4, 1, 2, 3, 4]); // 苹果自己的状态消息
        await server.SendUpdateAsync(Rect(0, 0, Quant(4)), Rect(16, 8, Full(Kinds(0, 0), End("m"))));
        await frames.Reader.ReadAsync(_stop.Token);
        Assert.Equal(White, Pixel(15, 7));
        Assert.False(server.UpdateRequests.TryTake(out _, 200)); // 服务器主动发，不逐帧请求

        await server.SendUpdateAsync(Rect(16, 8, [9, 1, 2, 3])); // 没见过的更新类型
        Assert.False(server.Pushes.Take(_stop.Token));
        Assert.DoesNotContain(1011, server.Encodings.Take(_stop.Token));
        Assert.False(server.UpdateRequests.Take(_stop.Token)); // 重新取整个画面

        // 服务器改过来之前发出的不再处理，之后照常逐帧请求和显示
        await server.SendUpdateAsync(Rect(16, 8, [9]));
        Assert.True(server.UpdateRequests.Take(_stop.Token));
        await server.SendUpdateAsync(server.Zrle(0, 0, 16, 8, [1, 0, 0, 255]));
        while (Pixel(15, 7) != Red) await frames.Reader.ReadAsync(_stop.Token);
        Assert.False(run.IsCompleted);
        await _stop.CancelAsync();
        await run;

        uint Pixel(int x, int y)
        {
            lock (session.Framebuffer.Gate)
                return MemoryMarshal.Cast<byte, uint>(session.Framebuffer.Pixels.AsSpan())[y * session.Framebuffer.Width + x] & 0xFFFFFF;
        }

        static byte[] Rect(int w, int h, byte[] data)
        {
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            return FakeVncServer.Rect(0, 0, w, h, 1011, [.. length, .. data]);
        }
    }
}
