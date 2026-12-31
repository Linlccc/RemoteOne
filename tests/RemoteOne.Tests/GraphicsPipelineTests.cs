using System.Buffers.Binary;
using System.Text;
using RemoteOne.Core;
using RemoteOne.Core.Rdp;

namespace RemoteOne.Tests;

/// <summary>GNOME 远程桌面用的图形管线。服务器那一侧的编码由 <see cref="RemoteFxEncoder"/> 完成。</summary>
public sealed class GraphicsPipelineTests
{
    static byte[] Decompress(params byte[] data) => new GraphicsBulk().Decompress(data).ToArray();

    [Theory] // 压缩的一段：0xE0、0x24、数据、末尾没用到的位数
    [InlineData(new byte[] { 0b1100_1000, 3 }, new byte[] { 1 })]
    [InlineData(new byte[] { 0b1100_1000, 0xA3 }, new byte[] { 1 })]
    [InlineData(new byte[] { 0b0011_0010, 0b1000_0000, 7 }, new byte[] { 0x65 })]
    [InlineData(new byte[] { 0b1100_1110, 0b1001_1011, 0b0001_1001, 0b0100_0000, 6 }, new byte[] { 1, 2, 0xFF, 0x65 })]
    [InlineData(new byte[] { 0b0011_0010, 0b1100_0100, 0b0011_0000, 1 }, new byte[] { 0x65, 0x65, 0x65, 0x65, 0x65 })]
    [InlineData(new byte[] { 0b1110_0101, 0b0001_0000, 0, 1, 0b1111_0000, 0 }, new byte[] { 8, 0xF0 })]
    public void Decompresses_a_segment(byte[] data, byte[] expected) => Assert.Equal(expected, Decompress([0xE0, 0x24, .. data]));

    [Fact]
    public void Decompresses_long_and_overlapping_matches() =>
        Assert.Equal(string.Concat(Enumerable.Repeat("ABC", 20)), Encoding.ASCII.GetString(Decompress(0xE0, 0x24, 0x20, 0x90, 0x88, 0x71, 0x1F, 0xB2, 1)));

    [Fact]
    public void Decompresses_several_segments_that_refer_to_each_other() // MS-RDPEGFX 4.1.2.2 的例子
    {
        byte[] data =
        [
            0xE1, 3, 0, 0x2B, 0, 0, 0,
            17, 0, 0, 0, 0x04, .. "The quick brown "u8,
            14, 0, 0, 0, 0x04, .. "fox jumps ove"u8,
            16, 0, 0, 0, 0x24, 0x39, 0x08, 0x0E, 0x91, 0xF8, 0xD8, 0x61, 0x3D, 0x1E, 0x44, 0x06, 0x43, 0x79, 0x9C, 2,
        ];
        Assert.Equal("The quick brown fox jumps over the lazy dog", Encoding.ASCII.GetString(Decompress(data)));
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0xE0 })]
    [InlineData(new byte[] { 0x55, 0x04, 1 })]
    [InlineData(new byte[] { 0xE1, 1, 0, 5, 0, 0, 0, 200, 0, 0, 0, 4 })]
    [InlineData(new byte[] { 0xE1, 1, 0, 5, 0, 0, 0, 2, 0, 0, 0, 4, 1 })] // 声称 5 字节，实际 1 字节
    public void Rejects_broken_compressed_data(byte[] data) => Assert.Throws<RemoteSessionException>(() => Decompress(data));

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(300)]
    public void Reads_back_the_encoded_coefficients(int step)
    {
        var random = new Random(step);
        var values = new short[4096];
        for (int i = 0; i < values.Length; i += random.Next(1, step * 2)) values[i] = (short)random.Next(-900, 900);
        var read = new short[4096];
        TileDecoder.ReadCoefficients(RemoteFxEncoder.WriteCoefficients(values), read);
        Assert.Equal(values, read);
    }

    /// <summary>颜色渐变加一条硬边，解码后和原图几乎一样。</summary>
    static uint Pixel(int x, int y) => x > 90 && y > 40 ? 0xFF20C0F0 : 0xFF000000 | (uint)(x * 2) << 16 | (uint)(y * 2) << 8 | (uint)(255 - x - y);

    static void AssertClose(uint expected, uint actual)
    {
        for (int shift = 0; shift < 32; shift += 8)
            Assert.InRange((int)(actual >> shift & 0xFF) - (int)(expected >> shift & 0xFF), -4, 4);
    }

    [Fact]
    public void Decodes_a_tile()
    {
        var (y, cb, cr) = RemoteFxEncoder.Encode((x, row) => Pixel(x + 64, row));
        var pixels = new uint[4096];
        TileDecoder.Decode(y, cb, cr, RemoteFxEncoder.Quant, RemoteFxEncoder.Quant, RemoteFxEncoder.Quant, pixels);
        for (int i = 0; i < pixels.Length; i++) AssertClose(Pixel(i % 64 + 64, i / 64), pixels[i]);
    }

    readonly RemoteFramebuffer _screen = new(PixelOrder.Rgba);

    uint At(int x, int y) => BinaryPrimitives.ReadUInt32LittleEndian(_screen.Pixels.AsSpan((y * _screen.Width + x) * 4));

    static byte[] U16(params ReadOnlySpan<int> values)
    {
        var bytes = new byte[values.Length * 2];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), (ushort)values[i]);
        return bytes;
    }

    static byte[] U32(int value) => BitConverter.GetBytes(value);

    static byte[] Command(int id, params byte[] body) => [.. U16(id, 0), .. U32(body.Length + 8), .. body];

    /// <summary>不压缩地包成通道上的一条消息。</summary>
    static byte[] Message(params byte[][] commands) => [0xE0, 0x04, .. commands.SelectMany(c => c)];

    static byte[] CreateSurface(int id, int width, int height) => Command(9, [.. U16(id, width, height), 0x20]);
    static byte[] MapSurface(int id, int x, int y) => Command(15, [.. U16(id, 0), .. U32(x), .. U32(y)]);
    static byte[] Reset(int width, int height) => Command(14, [.. U32(width), .. U32(height), .. new byte[324]]);
    static byte[] Block(int type, params byte[] body) => [.. U16(type), .. U32(body.Length + 6), .. body];

    static byte[] Frame(int number, params byte[][] commands) => Message([Command(11, [.. U32(0), .. U32(number)]), .. commands, Command(12, U32(number))]);

    /// <summary>用渐进编码画出 <paramref name="clip"/> 碰到的所有图块。</summary>
    static byte[] Draw(int surface, (int X, int Y, int Width, int Height) clip, byte tileFlags = 0, int tileType = 0xCCC5)
    {
        var tiles = new List<byte[]>();
        for (int y = clip.Y / 64; y * 64 < clip.Y + clip.Height; y++)
            for (int x = clip.X / 64; x * 64 < clip.X + clip.Width; x++)
            {
                var (luma, cb, cr) = RemoteFxEncoder.Encode((i, j) => Pixel(x * 64 + i, y * 64 + j));
                tiles.Add(Block(tileType, [0, 0, 0, .. U16(x, y), tileFlags, .. (byte[])U16(luma.Length, cb.Length, cr.Length, 0), .. luma, .. cb, .. cr]));
            }
        byte[] all = [.. tiles.SelectMany(t => t)];
        byte[] stream =
        [
            .. Block(0xCCC0, [.. U32(unchecked((int)0xCACCACCA)), .. U16(0x100)]), .. Block(0xCCC3, [0, .. U16(64), 0]), .. Block(0xCCC1, [.. U32(0), .. U16(1)]),
            .. Block(0xCCC4, [64, .. U16(1), 1, 0, 0, .. U16(tiles.Count), .. U32(all.Length), .. U16(clip.X, clip.Y, clip.Width, clip.Height), .. RemoteFxEncoder.Quant, .. all]),
            .. Block(0xCCC2),
        ];
        return Command(2, [.. U16(surface, 9), .. U32(1), 0x20, .. U32(stream.Length), .. stream]);
    }

    [Fact]
    public void Draws_a_frame_and_acknowledges_it()
    {
        var graphics = new GraphicsPipeline(_screen);
        var replies = new List<byte[]>();
        Assert.False(graphics.IsActive);
        Assert.True(graphics.Process(Message(Reset(200, 150), CreateSurface(1, 130, 100), MapSurface(1, 50, 20)), replies));
        Assert.True(graphics.IsActive);
        Assert.Empty(replies);
        Assert.Equal((200, 150), (_screen.Width, _screen.Height));

        Assert.True(graphics.Process(Frame(77, Draw(1, (10, 5, 120, 95))), replies));
        for (int y = 0; y < 95; y++)
            for (int x = 0; x < 120; x++) AssertClose(Pixel(x + 10, y + 5), At(x + 60, y + 25));
        Assert.Equal(0u, At(59, 60) & 0xFFFFFF); // 图块里在有效范围以外的部分不画
        Assert.Equal(0u, At(100, 24) & 0xFFFFFF);
        // 确认报文：编号 13，长度 20，排队数 0，帧号 77，共 1 帧
        Assert.Equal(Command(13, [.. U32(0), .. U32(77), .. U32(1)]), Assert.Single(replies));

        replies.Clear();
        Assert.False(graphics.Process(Frame(78), replies)); // 没画东西的帧也要确认
        Assert.Equal(Command(13, [.. U32(0), .. U32(78), .. U32(2)]), Assert.Single(replies));
    }

    [Fact]
    public void Shows_nothing_until_the_frame_is_complete()
    {
        var graphics = new GraphicsPipeline(_screen);
        graphics.Process(Message(Reset(64, 64), CreateSurface(1, 64, 64), MapSurface(1, 0, 0)), []);
        byte[] whole = Frame(1, Draw(1, (0, 0, 64, 64)));
        byte[] end = Command(12, U32(1));
        Assert.False(graphics.Process(whole[..^end.Length], []));
        Assert.Equal(0u, At(30, 30));
        Assert.True(graphics.Process(Message(end), []));
        AssertClose(Pixel(30, 30), At(30, 30));
    }

    [Fact]
    public void Fills_and_moves_parts_of_a_surface()
    {
        var graphics = new GraphicsPipeline(_screen);
        graphics.Process(Message(Reset(100, 100), CreateSurface(1, 100, 100), MapSurface(1, 0, 0)), []);
        graphics.Process(Frame(1,
            Command(4, [.. U16(1), 0x10, 0x20, 0x30, 0, .. U16(1), .. U16(0, 0, 100, 10)]), // 颜色顺序是 B、G、R
            Command(4, [.. U16(1), 0xFF, 0, 0, 0, .. U16(1), .. U16(0, 10, 100, 20)]),
            Command(5, [.. U16(1, 1), .. U16(0, 0, 100, 20), .. U16(1), .. U16(0, 5)])), []); // 往下移 5 行，和原来的位置重叠
        Assert.Equal(0xFF102030, At(3, 2));
        Assert.Equal(0xFF102030, At(3, 14));
        Assert.Equal(0xFFFF0000, At(3, 15));
        Assert.Equal(0xFFFF0000, At(99, 24));
        Assert.Equal(0u, At(99, 25));
    }

    [Fact]
    public void Follows_the_remote_size()
    {
        var graphics = new GraphicsPipeline(_screen);
        graphics.Process(Message(Reset(64, 64), CreateSurface(1, 64, 64), MapSurface(1, 0, 0)), []);
        graphics.Process(Message(Command(10, U16(1)), Reset(128, 70), CreateSurface(2, 128, 70), MapSurface(2, 0, 0)), []);
        graphics.Process(Frame(1, Draw(2, (0, 0, 128, 70))), []);
        Assert.Equal((128, 70), (_screen.Width, _screen.Height));
        AssertClose(Pixel(127, 69), At(127, 69));
        Assert.Throws<RemoteSessionException>(() => graphics.Process(Frame(2, Draw(1, (0, 0, 64, 64))), []));
    }

    [Fact]
    public void Reports_encodings_it_cannot_show()
    {
        var graphics = new GraphicsPipeline(_screen);
        graphics.Process(Message(Reset(64, 64), CreateSurface(1, 64, 64), MapSurface(1, 0, 0)), []);
        foreach (byte[] command in new[] { Draw(1, (0, 0, 64, 64), tileFlags: 1), Draw(1, (0, 0, 64, 64), tileType: 0xCCC6), Command(1, new byte[20]) })
            Assert.Contains("不支持", Assert.Throws<RemoteSessionException>(() => graphics.Process(Message(command), [])).Message);
    }

    /// <summary>服务器的数据不可信：随便改几个字节，只能是画错或报错，不能是别的异常。</summary>
    [Fact]
    public void Survives_damaged_data()
    {
        var random = new Random(5);
        byte[] good = Frame(1, Draw(1, (0, 0, 100, 100)), Command(4, [.. U16(1), 1, 2, 3, 0, .. U16(1), .. U16(0, 0, 50, 10)]), Command(5, [.. U16(1, 1), .. U16(0, 0, 40, 20), .. U16(1), .. U16(5, 5)]));
        for (int round = 0; round < 3000; round++)
        {
            var graphics = new GraphicsPipeline(_screen);
            graphics.Process(Message(Reset(100, 100), CreateSurface(1, 100, 100), MapSurface(1, 0, 0)), []);
            byte[] bad = [.. good];
            for (int i = random.Next(1, 4); i > 0; i--) bad[random.Next(2, round % 2 == 0 ? 160 : bad.Length)] = (byte)random.Next(256);
            try { graphics.Process(round % 5 == 0 ? bad[..random.Next(bad.Length)] : bad, []); }
            catch (RemoteSessionException) { }
        }
    }

    [Fact]
    public void Hello_asks_for_pictures_without_h264() =>
        Assert.Equal(new byte[] { 0x12, 0, 0, 0, 22, 0, 0, 0, 1, 0, 1, 7, 10, 0, 4, 0, 0, 0, 0x20, 0, 0, 0 }, GraphicsPipeline.Hello());

    [Fact]
    public void Declares_the_graphics_pipeline_in_the_connect_request()
    {
        byte[] core = [.. U16(0xC001, 234), .. new byte[230]];
        core[144] = 0x21; // earlyCapabilityFlags 原有的内容不能动
        byte[] frame = [3, 0, 1, 1, 2, 0xF0, 0x80, .. "Duca"u8, 0x80, 234, .. core];
        byte[] before = [.. frame];
        Assert.True(ConnectRequest.AddGraphicsPipeline(frame));
        int changed = Assert.Single(Enumerable.Range(0, frame.Length), i => frame[i] != before[i]);
        Assert.Equal(13 + 145, changed);
        Assert.Equal(1, frame[changed]);
        Assert.False(ConnectRequest.AddGraphicsPipeline(new byte[200]));
    }

    [Fact]
    public void Replaces_the_user_name_with_the_routing_token()
    {
        byte[] negotiation = [1, 0, 8, 0, 3, 0, 0, 0];
        byte[] user = [.. "Cookie: mstshash=me\r\n"u8];
        byte[] request = [3, 0, 0, (byte)(11 + user.Length + 8), (byte)(6 + user.Length + 8), 0xE0, 0, 0, 0, 0, 0, .. user, .. negotiation];
        byte[] token = [.. "Cookie: msts=123456789\r\n"u8];
        byte[] expected = [3, 0, 0, (byte)(11 + token.Length + 8), (byte)(6 + token.Length + 8), 0xE0, 0, 0, 0, 0, 0, .. token, .. negotiation];
        Assert.Equal(expected, ConnectRequest.WithRoutingToken(request, token));
        Assert.Equal(expected, ConnectRequest.WithRoutingToken(request, token.AsSpan()[..^2]));
    }
}
