using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using AwAUI.Imaging;
using RemoteOne.Core;
using RemoteOne.Core.Vnc;

namespace RemoteOne.Tests;

public sealed class TightTests : IDisposable
{
    /// <summary>29×21 的渐变图，由 macOS 的 sips 生成：前一张颜色减半采样，后一张不减。</summary>
    const string
        Subsampled = "/9j/wAARCAAVAB0DASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9sAQwAGBgYGBgYKBgYKDgoKCg4SDg4ODhIXEhISEhIXHBcXFxcXFxwcHBwcHBwcIiIiIiIiJycnJycsLCwsLCwsLCws/9sAQwEHBwcLCgsTCgoTLh8aHy4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4uLi4u/90ABAAC/9oADAMBAAIRAxEAPwDyC30kIOlXxp/YCuyXT+wFW4NKLnpXvcQcXKC+r4ZnlZNm2zbOOg0oueldBb6JlPu121lonQla6WLSAq4xXg5dQdS9bEPc/SMBn9lZM//Q14bOJjzXR2WnwHFY8HWunse1fE5c3UxF56n5Xl1WaS1Nu2sYVAxV4W0YpsHSrdfQ53XnTpJQdj77Kaknuz//2Q==",
        Full = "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";

    static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(20));
    readonly RemoteFramebuffer _screen = new(PixelOrder.Bgra);
    readonly MemoryStream _zlibOutput = new();
    readonly ZLibStream _zlib;

    public TightTests()
    {
        _zlib = new(_zlibOutput, CompressionLevel.Fastest);
        _screen.Resize(40, 30);
    }

    public void Dispose()
    {
        _stop.Dispose();
        _zlib.Dispose();
    }

    uint Pixel(int x, int y) => MemoryMarshal.Cast<byte, uint>(_screen.Pixels.AsSpan())[y * _screen.Width + x] & 0xffffff;

    static byte[] Section(byte[] data)
    {
        int n = data.Length;
        return n < 128 ? [(byte)n, .. data] : n < 16384 ? [(byte)(n | 128), (byte)(n >> 7), .. data] : [(byte)(n | 128), (byte)(n >> 7 | 128), (byte)(n >> 14), .. data];
    }

    byte[] Compress(byte[] data)
    {
        _zlibOutput.SetLength(0);
        _zlib.Write(data);
        _zlib.Flush();
        return Section(_zlibOutput.ToArray());
    }

    async Task<bool> Draw(TightDecoder decoder, PixelRegion region, params byte[] body)
    {
        using var input = new MemoryStream(body);
        bool usedJpeg = await decoder.ReadAsync(input, _screen, region, default);
        Assert.Equal(input.Length, input.Position); // 不多读也不少读
        return usedJpeg;
    }

    [Fact]
    public async Task Draws_each_kind_of_rectangle()
    {
        using var decoder = new TightDecoder(highColor: false);
        await Draw(decoder, new(0, 0, 40, 30), 0x80, 0x11, 0x22, 0x33);
        Assert.Equal((0x112233u, 0x112233u), (Pixel(0, 0), Pixel(39, 29)));

        // 两种颜色，每行按字节对齐，不到 12 字节的不压缩
        await Draw(decoder, new(1, 2, 9, 2), 0x40, 1, 1, 255, 0, 0, 0, 0, 255, 0b0101_0101, 0x80, 0, 0);
        Assert.Equal((0xff0000u, 0x0000ffu, 0x0000ffu, 0xff0000u), (Pixel(1, 2), Pixel(2, 2), Pixel(9, 2), Pixel(9, 3)));

        // 原样的颜色和调色板，共用同一条 zlib 流
        byte[] colors = [.. Enumerable.Range(0, 10 * 4).SelectMany(i => new byte[] { (byte)i, (byte)(i * 2), (byte)(i * 3) })];
        await Draw(decoder, new(5, 5, 10, 4), [0x00, .. Compress(colors)]);
        Assert.Equal((0x000000u, 39u << 16 | 78 << 8 | 117), (Pixel(5, 5), Pixel(14, 8)));
        byte[] palette = [.. Enumerable.Range(0, 5).SelectMany(i => new byte[] { (byte)(i * 10), 0, 1 })];
        await Draw(decoder, new(0, 10, 20, 10), [0x40, 1, 4, .. palette, .. Compress([.. Enumerable.Range(0, 200).Select(i => (byte)(i % 5))])]);
        Assert.Equal((0x000001u, 0x280001u), (Pixel(0, 10), Pixel(19, 19)));
        Assert.Equal(0x112233u, Pixel(20, 10)); // 旁边的没动
    }

    [Fact]
    public async Task Undoes_the_gradient_filter()
    {
        const int Width = 12, Height = 7;
        byte[] plain = new byte[Width * Height * 3], filtered = new byte[plain.Length];
        new Random(1).NextBytes(plain);
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                for (int c = 0; c < 3; c++)
                    filtered[At(x, y, c)] = (byte)(plain[At(x, y, c)] - Math.Clamp(Value(x - 1, y, c) + Value(x, y - 1, c) - Value(x - 1, y - 1, c), 0, 255));
        using var decoder = new TightDecoder(highColor: false);
        await Draw(decoder, new(3, 4, Width, Height), [0x40, 2, .. Compress(filtered)]);
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                Assert.Equal((uint)(Value(x, y, 0) << 16 | Value(x, y, 1) << 8 | Value(x, y, 2)), Pixel(3 + x, 4 + y));

        static int At(int x, int y, int c) => (y * Width + x) * 3 + c;
        int Value(int x, int y, int c) => x < 0 || y < 0 ? 0 : plain[At(x, y, c)];
    }

    [Fact]
    public async Task High_color_pixels_take_two_bytes()
    {
        using var decoder = new TightDecoder(highColor: true);
        await Draw(decoder, new(0, 0, 4, 4), 0x80, 0x00, 0xf8);
        Assert.Equal(0xff0000u, Pixel(3, 3));
    }

    [Theory]
    [InlineData(Full, 3)]
    [InlineData(Subsampled, 30)] // 颜色减半采样时，放大的算法各家不同，边缘会差一些
    public async Task Jpeg_matches_another_decoder(string data, int tolerance)
    {
        byte[] jpeg = Convert.FromBase64String(data);
        using var decoder = new TightDecoder(highColor: false);
        for (int i = 0; i < 2; i++) Assert.True(await Draw(decoder, new(7, 5, 29, 21), [0x90, .. Section(jpeg)])); // 实例可以反复用
        using var expected = JpegCodec.Decode(jpeg);
        double sum = 0;
        for (int y = 0; y < 21; y++)
            for (int x = 0; x < 29; x++)
            {
                var (color, pixel) = (expected.GetPixel(x, y), Pixel(7 + x, 5 + y));
                foreach (int difference in new[] { (int)MathF.Round(color.R * 255) - (int)(pixel >> 16), (int)MathF.Round(color.G * 255) - (int)(pixel >> 8 & 255), (int)MathF.Round(color.B * 255) - (int)(pixel & 255) })
                {
                    Assert.InRange(Math.Abs(difference), 0, tolerance);
                    sum += Math.Abs(difference);
                }
            }
        Assert.InRange(sum / (29 * 21 * 3), 0, 5);
        Assert.Equal(0u, Pixel(6, 5));
    }

    [Fact]
    public async Task Damaged_data_is_refused()
    {
        using var decoder = new TightDecoder(highColor: false);
        byte[] jpeg = Convert.FromBase64String(Full);
        foreach (byte[] body in new byte[][]
        {
            [0xa0], [0x40, 3], [0x40, 1, 0, 1, 1, 1], [0x90, .. Section(jpeg[..200])], [0x90, .. Section([1, 2, 3])],
            [0x90, .. Section([.. jpeg[..8], 9, 9, 9, 9, .. jpeg[12..]])],
        })
            await Assert.ThrowsAnyAsync<Exception>(() => Draw(decoder, new(0, 0, 29, 21), body));
        // 随机改坏的图不能越界或卡住
        var random = new Random(7);
        for (int i = 0; i < 300; i++)
        {
            byte[] broken = [.. jpeg];
            for (int n = 0; n < 3; n++) broken[random.Next(broken.Length)] = (byte)random.Next(256);
            try { await Draw(decoder, new(0, 0, 29, 21), [0x90, .. Section(broken)]); }
            catch (RemoteSessionException) { }
        }
    }

    // ---------------------------------------------------------------- 会话

    async Task<(VncSession Session, Task Run)> Connect(FakeVncServer server, PictureQuality quality = PictureQuality.Auto, bool exclusive = false)
    {
        var session = new VncSession("127.0.0.1", server.Port, new("", ""), quality: quality, exclusive: exclusive);
        var run = session.RunAsync(_stop.Token);
        server.UpdateRequests.Take(_stop.Token);
        await Task.Yield();
        return (session, run);
    }

    [Theory]
    [InlineData(PictureQuality.Auto, 7, -32 + 8)]
    [InlineData(PictureQuality.Best, 16, null)]
    [InlineData(PictureQuality.Balanced, 7, -32 + 6)]
    [InlineData(PictureQuality.Fast, 7, -32 + 2)]
    public async Task Quality_decides_the_encodings(PictureQuality quality, int first, int? jpeg)
    {
        using var server = new FakeVncServer();
        var (_, run) = await Connect(server, quality);
        int[] encodings = server.Encodings.Take(_stop.Token);
        Assert.Equal(first, encodings[0]);
        Assert.Equal(jpeg is { } level ? [level] : Array.Empty<int>(), encodings.Where(e => e is >= -32 and <= -23));
        Assert.True(server.Shared);
        await _stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Exclusive_sessions_ask_the_server_to_drop_the_others()
    {
        using var server = new FakeVncServer();
        var (_, run) = await Connect(server, exclusive: true);
        Assert.False(server.Shared);
        await _stop.CancelAsync();
        await run;
    }

    [Theory]
    [InlineData("003.889", true, true)]
    [InlineData("003.889", false, false)]
    [InlineData("003.008", true, false)]
    public async Task Knows_that_a_mac_ignores_exclusive(string version, bool exclusive, bool ignored)
    {
        using var server = new FakeVncServer { Version = version };
        var (session, run) = await Connect(server, exclusive: exclusive);
        Assert.Equal(ignored, session.IgnoresExclusive);
        await _stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Last_rect_ends_an_update_and_metrics_are_counted()
    {
        using var server = new FakeVncServer();
        var (session, run) = await Connect(server);
        await server.SendRawAsync([0, 0, 0xff, 0xff]);
        await server.SendRectAsync(FakeVncServer.Tight(0, 0, 100, 80, 0x80, 1, 2, 3));
        await server.SendRectAsync(FakeVncServer.Rect(0, 0, 0, 0, -224, []));
        Assert.True(server.UpdateRequests.TryTake(out bool incremental, Wait));
        Assert.True(incremental);
        Assert.True(SpinWait.SpinUntil(() => session.Metrics.Frames == 1, Wait));
        Assert.Contains("Tight", session.Metrics.Encoding);
        Assert.True(session.Metrics.BytesReceived > 0);
        await _stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Fences_are_answered_and_measure_the_latency()
    {
        using var server = new FakeVncServer();
        var (session, run) = await Connect(server);
        await server.SendRawAsync([248, 0, 0, 0, 0x80, 0, 0, 1, 3, 7, 8, 9]);
        Assert.True(server.Fences.TryTake(out byte[]? answer, Wait));
        Assert.Equal([0, 0, 0, 0, 0, 0, 1, 3, 7, 8, 9], answer);
        Assert.True(server.Fences.TryTake(out byte[]? question, Wait)); // 客户端自己测延迟
        Assert.Equal(0x80, question[3]);
        await server.SendRawAsync([248, 0, 0, 0, 0, .. question[4..]]);
        Assert.True(SpinWait.SpinUntil(() => session.Metrics.Latency is not null, Wait));
        Assert.InRange(session.Metrics.Latency!.Value, TimeSpan.Zero, Wait);
        await _stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Servers_that_can_push_are_asked_to()
    {
        using var server = new FakeVncServer();
        var (_, run) = await Connect(server);
        await server.SendRawAsync([150]);
        Assert.True(server.Continuous.TryTake(out byte[]? enable, Wait));
        Assert.Equal([1, 0, 0, 0, 0, 0, 100, 0, 80], enable);
        await server.SendUpdateAsync(FakeVncServer.Rect(0, 0, 60, 50, -223, [])); // 桌面变小，范围跟着变
        Assert.True(server.Continuous.TryTake(out enable, Wait));
        Assert.Equal([1, 0, 0, 0, 0, 0, 60, 0, 50], enable);
        await _stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Key_positions_are_sent_when_the_server_knows_them()
    {
        using var server = new FakeVncServer();
        var (session, run) = await Connect(server);
        await server.SendUpdateAsync(FakeVncServer.Rect(0, 0, 0, 0, -258, []));
        // 客户端读完这一帧之前就会请求下一帧，所以用同步消息的应答来确认它已经处理完
        await server.SendRawAsync([248, 0, 0, 0, 0x80, 0, 0, 1, 1, 7]);
        Assert.True(server.Fences.TryTake(out _, Wait));
        session.SendKey(new("KeyA", "a", true));
        Assert.True(server.KeyCodes.TryTake(out byte[]? key, Wait));
        Assert.Equal((1, 0x61u, 0x1eu), (key[2], BinaryPrimitives.ReadUInt32BigEndian(key.AsSpan(3)), BinaryPrimitives.ReadUInt32BigEndian(key.AsSpan(7))));
        session.SendCharacter(new('中'));
        Assert.True(server.Keys.TryTake(out var character, Wait));
        Assert.Equal((0x0100_4e2du, true), character);
        await _stop.CancelAsync();
        await run;
    }

    // ---------------------------------------------------------------- 公用的部分

    [Fact]
    public async Task Queue_keeps_only_the_last_waiting_move()
    {
        var queue = new OutgoingQueue();
        queue.AddMove([1]);
        queue.AddMove([2]);
        queue.Add([3]);
        queue.AddMove([4]);
        queue.AddMove([5]);
        Assert.Equal([2, 3, 5], await queue.TakeAsync(_stop.Token));
        var next = queue.TakeAsync(_stop.Token);
        queue.AddMove([6]);
        queue.Add([7]);
        Assert.Equal([6, 7], await next);
        queue.Add([8]);
        queue.Clear();
        next = queue.TakeAsync(_stop.Token);
        await Task.Delay(30);
        Assert.False(next.IsCompleted);
        queue.Add([9]);
        Assert.Equal([9], await next.WaitAsync(Wait));
    }

    [Fact]
    public void Only_changed_areas_are_copied()
    {
        var screen = new RemoteFramebuffer(PixelOrder.Bgra);
        screen.Resize(100, 100);
        var target = new uint[100 * 100];
        Assert.True(Copy());
        screen.Pixels.AsSpan().Fill(9);
        screen.MarkDirty(new(0, 0, 10, 10));
        screen.MarkDirty(new(90, 90, 10, 10));
        Assert.True(Copy());
        Assert.Equal((0xff090909u, 0xff090909u, 0xff000000u), (target[0], target[^1], target[50 * 100 + 50])); // 中间没变，不复制
        for (int i = 0; i < 100; i++) screen.MarkDirty(new(i, i, 1, 1)); // 很多零散的小块也都不会漏
        Assert.True(Copy());
        Assert.All(Enumerable.Range(0, 100), i => Assert.Equal(0xff090909u, target[i * 100 + i]));

        unsafe bool Copy()
        {
            fixed (uint* p = target) return screen.CopyDirtyTo((nint)p, 400, 100, 100, full: false);
        }
    }
}
