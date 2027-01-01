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
        var tile = new TileState();
        for (int plane = 0; plane < 3; plane++)
        {
            RemoteFxEncoder.Quant.CopyTo(tile.Quant.AsSpan(plane * 5));
            TileDecoder.ReadFirst(tile, plane, plane switch { 0 => y, 1 => cb, _ => cr }, difference: false);
        }
        TileDecoder.Render(tile, pixels);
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
    static byte[] Draw(int surface, (int X, int Y, int Width, int Height) clip)
    {
        var tiles = new List<byte[]>();
        for (int y = clip.Y / 64; y * 64 < clip.Y + clip.Height; y++)
            for (int x = clip.X / 64; x * 64 < clip.X + clip.Width; x++)
            {
                var (luma, cb, cr) = RemoteFxEncoder.Encode((i, j) => Pixel(x * 64 + i, y * 64 + j));
                tiles.Add(Block(0xCCC5, [0, 0, 0, .. U16(x, y), 0, .. (byte[])U16(luma.Length, cb.Length, cr.Length, 0), .. luma, .. cb, .. cr]));
            }
        return DrawTiles(surface, [clip], tiles);
    }

    /// <param name="progressive">各种清晰度还差的位数，所有子带都一样。</param>
    static byte[] DrawTiles(int surface, (int X, int Y, int Width, int Height)[] clips, List<byte[]> tiles, bool extrapolated = false, params ReadOnlySpan<byte> progressive)
    {
        byte[] all = [.. tiles.SelectMany(t => t)];
        var quants = new List<byte>();
        foreach (byte missing in progressive) quants.AddRange([50, .. Enumerable.Repeat((byte)(missing * 0x11), 15)]);
        byte[] stream =
        [
            .. Block(0xCCC0, [.. U32(unchecked((int)0xCACCACCA)), .. U16(0x100)]), .. Block(0xCCC3, [0, .. U16(64), 0]), .. Block(0xCCC1, [.. U32(0), .. U16(1)]),
            .. Block(0xCCC4, [64, .. U16(clips.Length), 1, (byte)progressive.Length, (byte)(extrapolated ? 1 : 0), .. U16(tiles.Count), .. U32(all.Length),
                .. clips.SelectMany(c => U16(c.X, c.Y, c.Width, c.Height)), .. RemoteFxEncoder.Quant, .. quants, .. all]),
            .. Block(0xCCC2),
        ];
        return Command(2, [.. U16(surface, 9), .. U32(1), 0x20, .. U32(stream.Length), .. stream]);
    }

    static byte[] Bitmap(int surface, int codec, (int X, int Y, int Width, int Height) at, byte[] data) =>
        Command(1, [.. U16(surface, codec), 0x20, .. U16(at.X, at.Y, at.X + at.Width, at.Y + at.Height), .. U32(data.Length), .. data]);

    /// <summary>ClearCodec 的一张图，三层都可以没有。</summary>
    static byte[] ClearBitmap(byte[]? background = null, byte[]? bands = null, byte[]? images = null, int glyph = -1) =>
    [
        (byte)(glyph < 0 ? 0 : 1), 0, .. glyph < 0 ? [] : U16(glyph),
        .. U32(background?.Length ?? 0), .. U32(bands?.Length ?? 0), .. U32(images?.Length ?? 0), .. background ?? [], .. bands ?? [], .. images ?? [],
    ];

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
        foreach (byte[] command in new[] { Bitmap(1, 11, (0, 0, 8, 8), new byte[20]), Bitmap(1, 8, (0, 0, 8, 8), ClearBitmap(images: [.. U16(0, 0, 8, 8), .. U32(1), 3, 0])) })
            Assert.Contains("不支持", Assert.Throws<RemoteSessionException>(() => graphics.Process(Message(command), [])).Message);
    }

    /// <summary>一个图块第一次传的内容，省掉最低的几位；<paramref name="quality"/> 是对应的清晰度编号，255 表示没有省。</summary>
    static byte[] FirstTile(short[][] planes, int missing, byte quality, int lowest, bool difference = false)
    {
        byte[][] data = [.. planes.Select(p => RemoteFxEncoder.WriteFirst(p, missing, lowest))];
        return Block(0xCCC6, [0, 0, 0, .. U16(0, 0), (byte)(difference ? 1 : 0), quality, .. U16(data[0].Length, data[1].Length, data[2].Length, 0), .. data.SelectMany(d => d)]);
    }

    static byte[] UpgradeTile(short[][] planes, int missing, int still, byte quality, int lowest)
    {
        var data = planes.Select(p => RemoteFxEncoder.WriteUpgrade(p, missing, still, lowest)).ToArray();
        return Block(0xCCC7, [0, 0, 0, .. U16(0, 0), quality, .. data.SelectMany(d => U16(d.Sparse.Length, d.Bits.Length)), .. data.SelectMany(d => (byte[])[.. d.Sparse, .. d.Bits])]);
    }

    /// <summary>Windows 先传模糊的画面，再分两次补清晰。补完后和一次传完的一模一样。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sharpens_a_tile_step_by_step(bool extrapolated)
    {
        static uint Picture(int x, int y) => Pixel(x + 50, y + 20);
        int lowest = extrapolated ? 81 : 64;
        var planes = RemoteFxEncoder.Transform(Picture, extrapolated);
        uint[] Show(params byte[][] tiles)
        {
            var graphics = new GraphicsPipeline(_screen);
            graphics.Process(Message(Reset(64, 64), CreateSurface(1, 64, 64), MapSurface(1, 0, 0)), []);
            int frame = 0;
            foreach (byte[] tile in tiles) graphics.Process(Frame(++frame, DrawTiles(1, [(0, 0, 64, 64)], [tile], extrapolated, 4, 2)), []);
            return [.. Enumerable.Range(0, 4096).Select(i => At(i % 64, i / 64))];
        }
        static int Error(uint[] pixels) => Enumerable.Range(0, 4096).Sum(i => Math.Abs((int)(pixels[i] >> 8 & 0xFF) - (int)(Picture(i % 64, i / 64) >> 8 & 0xFF)));

        uint[] whole = Show(FirstTile(planes, 0, 255, lowest));
        for (int i = 0; i < 4096; i++) AssertClose(Picture(i % 64, i / 64), whole[i]);
        byte[] first = FirstTile(planes, 4, 0, lowest), second = UpgradeTile(planes, 4, 2, 1, lowest), last = UpgradeTile(planes, 2, 0, 255, lowest);
        uint[] blurred = Show(first), better = Show(first, second);
        Assert.True(Error(blurred) > Error(better) && Error(better) > Error(whole), $"{Error(blurred)}、{Error(better)}、{Error(whole)}");
        Assert.Equal(whole, Show(first, second, last));

        // 只传和上次的差别：先传完整的一半，再传另一半
        short[][] half = [.. planes.Select(p => p.Select(v => (short)(v / 2)).ToArray())], rest = [.. planes.Select(p => p.Select(v => (short)(v - v / 2)).ToArray())];
        Assert.Equal(whole, Show(FirstTile(half, 0, 255, lowest), FirstTile(rest, 0, 255, lowest, difference: true)));
    }

    [Fact]
    public void Reuses_tiles_received_earlier_in_the_same_frame()
    {
        var graphics = new GraphicsPipeline(_screen);
        graphics.Process(Message(Reset(64, 64), CreateSurface(1, 64, 64), MapSurface(1, 0, 0)), []);
        var (y, cb, cr) = RemoteFxEncoder.Encode(Pixel);
        byte[] tile = Block(0xCCC5, [0, 0, 0, .. U16(0, 0), 0, .. U16(y.Length, cb.Length, cr.Length, 0), .. y, .. cb, .. cr]);
        graphics.Process(Frame(1, DrawTiles(1, [(0, 0, 10, 64)], [tile]), DrawTiles(1, [(20, 0, 10, 64)], [])), []);
        graphics.Process(Frame(2, DrawTiles(1, [(40, 0, 10, 64)], [])), []); // 下一帧就不能再用
        AssertClose(Pixel(5, 30), At(5, 30));
        Assert.Equal(0u, At(15, 30));
        AssertClose(Pixel(25, 30), At(25, 30));
        Assert.Equal(0u, At(45, 30));
    }

    const uint Blue = 0xFFFF0000, Green = 0xFF00FF00, Red = 0xFF0000FF, Gray = 0xFF808080; // 内存里是 R、G、B、255
    static readonly byte[] BlueBytes = [255, 0, 0], GreenBytes = [0, 255, 0], RedBytes = [0, 0, 255], GrayBytes = [128, 128, 128];

    GraphicsPipeline Small()
    {
        var graphics = new GraphicsPipeline(_screen);
        graphics.Process(Message(Reset(32, 16), CreateSurface(1, 32, 16), MapSurface(1, 0, 0)), []);
        return graphics;
    }

    [Fact]
    public void Draws_the_three_layers_of_a_clear_bitmap()
    {
        var graphics = Small();
        byte[] background = [.. GrayBytes, 10, .. GreenBytes, 0xFF, .. U16(300)]; // 第二段长得超出也只画满为止
        byte[] bands =
        [
            .. U16(1, 2, 2, 5), .. RedBytes, // 第 1、2 列，第 2 到 5 行，底色红
            1, 3, .. BlueBytes, .. GrayBytes, // 第 1 列：第 1、2 个像素单独给
            .. U16(0x4000), 2, // 第 2 列：同样两个像素，往下移一个
            .. U16(4, 4, 0, 3), .. RedBytes, .. U16(0x8000), // 第 4 列：和前面第 1 列完全一样
        ];
        byte[] raw = [.. U16(6, 0, 2, 1), .. U32(6), 0, .. RedBytes, .. BlueBytes];
        // 3 种颜色：先 2 个红，再依次红、绿、蓝；接着 1 个蓝和蓝本身
        byte[] palette = [.. U16(5, 2, 3, 2), .. U32(14), 2, 3, .. RedBytes, .. GreenBytes, .. BlueBytes, 0b1010, 2, 0b0010, 1];
        // 亮度 3 种写法都用到；色度各减 1 位，压缩成全 0
        byte[] plain = [.. U16(0, 7, 8, 1), .. U32(20 + 8 + 7 + 7), 1, .. U32(8), .. U32(7), .. U32(7), .. U32(0), 1, 0, 0, 0,
            10, 20, 30, 40, 50, 60, 70, 80, 0, 0, 2, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 0];
        graphics.Process(Frame(1, Bitmap(1, 8, (2, 1, 8, 8), ClearBitmap(background, bands, [.. raw, .. palette, .. plain]))), []);

        uint Bitmap1(int x, int y) => At(x + 2, y + 1);
        Assert.Equal((Gray, Gray, Green), (Bitmap1(0, 0), Bitmap1(0, 1), Bitmap1(3, 1)));
        Assert.Equal([Red, Blue, Gray, Red], Enumerable.Range(2, 4).Select(y => Bitmap1(1, y)));
        Assert.Equal([Red, Red, Blue, Gray], Enumerable.Range(2, 4).Select(y => Bitmap1(2, y)));
        Assert.Equal([Red, Blue, Gray, Red], Enumerable.Range(0, 4).Select(y => Bitmap1(4, y)));
        Assert.Equal((Red, Blue), (Bitmap1(6, 0), Bitmap1(7, 0)));
        Assert.Equal([Red, Red, Red], Enumerable.Range(5, 3).Select(x => Bitmap1(x, 2)));
        Assert.Equal([Green, Blue, Blue], Enumerable.Range(5, 3).Select(x => Bitmap1(x, 3)));
        Assert.Equal([0xFF0A0A0A, 0xFF141414, 0xFF505050], [Bitmap1(0, 7), Bitmap1(1, 7), Bitmap1(7, 7)]);
        Assert.Equal(0u, At(1, 1));
        Assert.Equal(0u, At(10, 1));
    }

    [Fact]
    public void Remembers_small_clear_bitmaps()
    {
        var graphics = Small();
        graphics.Process(Frame(1, Bitmap(1, 8, (0, 0, 4, 2), ClearBitmap([.. RedBytes, 8], glyph: 7)), Bitmap(1, 8, (10, 4, 4, 2), [3, 1, .. U16(7)])), []);
        Assert.Equal(Red, At(13, 5));
        Assert.Throws<RemoteSessionException>(() => graphics.Process(Frame(2, Bitmap(1, 8, (0, 0, 4, 2), [3, 2, .. U16(8)])), []));
        Assert.Throws<RemoteSessionException>(() => graphics.Process(Frame(3, Bitmap(1, 8, (0, 0, 4, 4), [3, 2, .. U16(7)])), []));
    }

    [Fact]
    public void Draws_plain_and_planar_bitmaps()
    {
        var graphics = Small();
        byte[] plain = [.. BlueBytes, 0, .. RedBytes, 0];
        // 平面：没有透明度，每行压缩。红色两行都是 200，绿色第二行比第一行少 1，蓝色是 0
        byte[] planar = [0x30, 0x13, 200, 0x04, 0x13, 50, 0x40, 1, 1, 1, 1, 0x04, 0x04];
        graphics.Process(Frame(1, Bitmap(1, 0, (0, 0, 2, 1), plain), Bitmap(1, 10, (4, 4, 4, 2), planar), Bitmap(1, 12, (0, 0, 2, 1), [1, 2, 3])), []);
        Assert.Equal((Blue, Red), (At(0, 0), At(1, 0)));
        Assert.Equal((0xFF0032C8, 0xFF0031C8), (At(4, 4), At(7, 5)));
    }

    [Fact]
    public void Keeps_pieces_of_the_screen_for_later()
    {
        var graphics = Small();
        byte[] key = new byte[8];
        graphics.Process(Frame(1,
            Command(4, [.. U16(1), 0, 0, 255, 0, .. U16(1), .. U16(0, 0, 4, 4)]),
            Command(6, [.. U16(1), .. key, .. U16(9), .. U16(2, 2, 6, 6)]), // 左上角四个像素是红的
            Command(7, [.. U16(9, 1), .. U16(2), .. U16(10, 10), .. U16(30, 14)])), []); // 第二处有一半在外面
        Assert.Equal((Red, 0u, 0u), (At(11, 11) , At(12, 11), At(11, 12)));
        Assert.Equal(Red, At(31, 15));
        graphics.Process(Frame(2, Command(8, U16(9)), Command(7, [.. U16(9, 1), .. U16(1), .. U16(20, 0)])), []);
        Assert.Equal(0u, At(20, 0));
    }

    /// <summary>服务器的数据不可信：随便改几个字节，只能是画错或报错，不能是别的异常。</summary>
    [Fact]
    public void Survives_damaged_data()
    {
        var random = new Random(5);
        var planes = RemoteFxEncoder.Transform(Pixel, extrapolated: true);
        byte[] bands = [.. U16(1, 2, 2, 5), 1, 2, 3, 1, 3, 1, 2, 3, 4, 5, 6, .. U16(0x4000), 2], palette = [.. U16(5, 2, 3, 2), .. U32(11), 2, 2, 1, 2, 3, 4, 5, 6, 3, 2, 1, 1];
        byte[] good = Frame(1, Bitmap(1, 8, (2, 1, 8, 8), ClearBitmap([1, 2, 3, 64], bands, palette, 3)), Bitmap(1, 10, (4, 4, 4, 2), [0x30, 0x13, 200, 4, 0x13, 50, 4, 4, 4]),
            Command(6, [.. U16(1), .. new byte[8], .. U16(9), .. U16(2, 2, 6, 6)]), Command(7, [.. U16(9, 1), .. U16(1), .. U16(10, 10)]),
            DrawTiles(1, [(0, 0, 64, 64)], [FirstTile(planes, 2, 0, 81), UpgradeTile(planes, 2, 0, 255, 81)], true, 2), Draw(1, (0, 0, 100, 100)), Command(4, [.. U16(1), 1, 2, 3, 0, .. U16(1), .. U16(0, 0, 50, 10)]), Command(5, [.. U16(1, 1), .. U16(0, 0, 40, 20), .. U16(1), .. U16(5, 5)]));
        for (int round = 0; round < 3000; round++)
        {
            var graphics = new GraphicsPipeline(_screen);
            graphics.Process(Message(Reset(100, 100), CreateSurface(1, 100, 100), MapSurface(1, 0, 0)), []);
            if (round == 0) Assert.True(graphics.Process(good, []));
            byte[] bad = [.. good];
            for (int i = random.Next(1, 4); i > 0; i--) bad[random.Next(2, round % 2 == 0 ? 400 : bad.Length)] = (byte)random.Next(256);
            try { graphics.Process(round % 5 == 0 ? bad[..random.Next(bad.Length)] : bad, []); }
            catch (RemoteSessionException) { }
        }
    }

    [Fact]
    public void Hello_asks_for_pictures_without_h264() =>
        Assert.Equal(Command(18, [.. U16(4), .. U32(0x80004), .. U32(4), .. U32(0), .. U32(0x80105), .. U32(4), .. U32(0),
            .. U32(0xA0002), .. U32(4), .. U32(0x20), .. U32(0xA0701), .. U32(4), .. U32(0xA0)]), GraphicsPipeline.Hello());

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
    public void Asks_for_16_bit_color_in_both_messages()
    {
        byte[] core = [.. U16(0xC001, 234), .. new byte[230]];
        core[140] = 24; // highColorDepth
        core[144] = 0x23; // 0x02 是 WANT_32BPP_SESSION
        byte[] connect = [3, 0, 1, 1, 2, 0xF0, 0x80, .. "Duca"u8, 0x80, 234, .. core];
        byte[] expected = [.. connect];
        (expected[13 + 140], expected[13 + 144]) = (16, 0x21);
        ConnectRequest.UseHighColor(connect);
        Assert.Equal(expected, connect);

        byte[] confirm = [9, 9, 9, .. U16(2, 28, 32, 1, 1, 1, 1180, 716), 9, 9];
        expected = [.. confirm];
        expected[3 + 4] = 16;
        ConnectRequest.UseHighColor(confirm);
        Assert.Equal(expected, confirm);

        byte[] other = [.. Enumerable.Range(0, 200).Select(i => (byte)i)];
        expected = [.. other];
        ConnectRequest.UseHighColor(other);
        Assert.Equal(expected, other);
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
