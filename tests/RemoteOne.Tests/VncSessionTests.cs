using System.Runtime.InteropServices;
using RemoteOne.Core;
using RemoteOne.Core.Vnc;

namespace RemoteOne.Tests;

public sealed class VncSessionTests : IDisposable
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(20));

    public void Dispose() => _stop.Dispose();

    /// <summary>运行会话，并让测试能逐个等待事件。</summary>
    sealed class Running : IAsyncDisposable
    {
        readonly System.Threading.Channels.Channel<SessionEvent> _events = System.Threading.Channels.Channel.CreateUnbounded<SessionEvent>();
        readonly CancellationTokenSource _stop;

        public Running(FakeVncServer server, CancellationTokenSource stop, string user = "", string password = "", bool syncClipboard = true, bool highColor = false)
        {
            _stop = stop;
            Session = new VncSession("127.0.0.1", server.Port, new(user, password), syncClipboard, highColor: highColor);
            Session.EventRaised += e => _events.Writer.TryWrite(e);
            Task = Session.RunAsync(stop.Token);
        }

        public VncSession Session { get; }
        public Task Task { get; }

        public async Task<SessionEvent> NextAsync()
        {
            var next = _events.Reader.ReadAsync().AsTask();
            if (await System.Threading.Tasks.Task.WhenAny(next, Task).WaitAsync(Wait) == Task && !next.IsCompleted) await Task;
            return await next.WaitAsync(Wait);
        }

        public uint Pixel(int x, int y) =>
            MemoryMarshal.Cast<byte, uint>(Session.Framebuffer.Pixels.AsSpan())[y * Session.Framebuffer.Width + x] & 0xFFFFFF;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Task;
        }
    }

    static async Task ConnectedAsync(Running r) => Assert.True(await r.NextAsync() is SessionConnected { DesktopName: "test" });

    [Theory]
    [InlineData("003.003", 1)]
    [InlineData("003.007", 1)]
    [InlineData("003.008", 1)]
    [InlineData("003.003", 2)]
    [InlineData("003.008", 2)]
    [InlineData("003.889", 30)]
    public async Task Connects_with_each_version_and_security(string version, byte security)
    {
        using var server = new FakeVncServer { Version = version, Security = security, Username = "lin", Password = "password" };
        await using var r = new Running(server, _stop, "lin", "password");
        await ConnectedAsync(r);
        Assert.Equal((100, 80), (r.Session.Framebuffer.Width, r.Session.Framebuffer.Height));
        Assert.False(server.UpdateRequests.Take(_stop.Token)); // 第一次要整屏
    }

    [Fact]
    public void Vnc_challenge_matches_openssl()
    {
        byte[] challenge = [.. Enumerable.Range(0, 16).Select(i => (byte)i)];
        Assert.Equal("b866924125c8eebb9debc1db61c538e2", Convert.ToHexStringLower(VncAuthentication.EncryptChallenge(challenge, "password")));
    }

    [Theory]
    [InlineData(2, "wrong", "bad")]
    [InlineData(30, "wrong", "bad")]
    [InlineData(2, "", "需要密码")]
    public async Task Rejected_credentials_report_the_reason(byte security, string password, string expected)
    {
        using var server = new FakeVncServer { Security = security, Username = "lin", Password = "password" };
        var session = new VncSession("127.0.0.1", server.Port, new("lin", password));
        var e = await Assert.ThrowsAsync<RemoteSessionException>(() => session.RunAsync(_stop.Token));
        Assert.Contains(expected, e.Message);
    }

    [Fact]
    public async Task Raw_and_overlapping_copyrect()
    {
        using var server = new FakeVncServer();
        await using var r = new Running(server, _stop);
        await ConnectedAsync(r);
        static uint Color(int x, int y) => (uint)(x << 16 | y << 8 | 7);
        await server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 100, 80, Color));
        Assert.True(await r.NextAsync() is FrameUpdated);
        Assert.Equal(Color(99, 79), r.Pixel(99, 79));

        // 向右下移动 1 像素，源和目标大面积重叠
        await server.SendUpdateAsync(FakeVncServer.Rect(1, 1, 50, 50, 1, [0, 0, 0, 0]));
        Assert.True(await r.NextAsync() is FrameUpdated);
        for (int y = 1; y <= 50; y++)
            for (int x = 1; x <= 50; x++)
                Assert.Equal(Color(x - 1, y - 1), r.Pixel(x, y));
        Assert.Equal(Color(51, 51), r.Pixel(51, 51));
    }

    [Fact]
    public async Task Zrle_all_tile_kinds_across_updates()
    {
        using var server = new FakeVncServer { Width = 70, Height = 3 };
        await using var r = new Running(server, _stop);
        await ConnectedAsync(r);
        byte[] a = [1, 2, 3], b = [4, 5, 6];
        const uint A = 0x030201, B = 0x060504;

        // 宽 70 分成 64 + 6 两块：纯色 + 原始像素
        await server.SendUpdateAsync(server.Zrle(0, 0, 70, 1, [1, .. a, 0, .. a, .. b, .. a, .. b, .. a, .. b]));
        Assert.True(await r.NextAsync() is FrameUpdated);
        Assert.Equal((A, A, B), (r.Pixel(63, 0), r.Pixel(64, 0), r.Pixel(69, 0)));

        // 同一条 zlib 流上的第二次更新：2 色打包调色板（每行补齐到字节）+ 普通游程
        await server.SendUpdateAsync(
            server.Zrle(0, 1, 9, 1, [2, .. a, .. b, 0b01000000, 0b10000000]),
            server.Zrle(9, 1, 61, 1, [128, .. a, 59, .. b, 0]));
        Assert.True(await r.NextAsync() is FrameUpdated);
        Assert.Equal((A, B, A, B), (r.Pixel(0, 1), r.Pixel(1, 1), r.Pixel(2, 1), r.Pixel(8, 1)));
        Assert.Equal((A, A, B), (r.Pixel(9, 1), r.Pixel(68, 1), r.Pixel(69, 1)));

        // 调色板游程：一段跨行的长游程和一个单像素
        await server.SendUpdateAsync(server.Zrle(0, 0, 10, 3, [130, .. a, .. b, 128, 24, 1, 129, 3]));
        Assert.True(await r.NextAsync() is FrameUpdated);
        Assert.Equal((A, B, B), (r.Pixel(4, 2), r.Pixel(5, 2), r.Pixel(9, 2)));
    }

    [Fact]
    public async Task Resize_requests_full_update_and_cursor_mask_is_applied()
    {
        using var server = new FakeVncServer();
        await using var r = new Running(server, _stop);
        await ConnectedAsync(r);
        Assert.False(server.UpdateRequests.Take(_stop.Token));
        await server.SendUpdateAsync(
            FakeVncServer.Rect(1, 0, 2, 1, -239, [10, 20, 30, 0, 40, 50, 60, 0, 0b10000000]),
            FakeVncServer.Rect(0, 0, 40, 30, -223, []));
        var image = await r.NextAsync() is CursorChanged cursor ? cursor.Image! : throw new InvalidOperationException("没有收到光标");
        Assert.Equal((1, 2), (image.HotspotX, image.Width));
        Assert.Equal(new byte[] { 10, 20, 30, 255, 0, 0, 0, 0 }, image.Pixels);
        Assert.True(await r.NextAsync() is FrameUpdated);
        Assert.Equal((40, 30), (r.Session.Framebuffer.Width, r.Session.Framebuffer.Height));
        Assert.True(server.UpdateRequests.Take(_stop.Token)); // 收到开头时提前要的
        Assert.False(server.UpdateRequests.Take(_stop.Token));
    }

    [Fact]
    public async Task Next_update_is_requested_before_the_current_one_arrives()
    {
        using var server = new FakeVncServer();
        await using var r = new Running(server, _stop);
        await ConnectedAsync(r);
        Assert.False(server.UpdateRequests.Take(_stop.Token));
        await server.BeginUpdateAsync(1);
        Assert.True(server.UpdateRequests.Take(_stop.Token)); // 矩形还没发
        await server.SendRectAsync(FakeVncServer.Raw(0, 0, 100, 80, (_, _) => 0x123456));
        Assert.True(await r.NextAsync() is FrameUpdated);
        Assert.Equal(0x123456u, r.Pixel(99, 79));
        Assert.False(server.UpdateRequests.TryTake(out _, 200)); // 每一帧只要一次
    }

    [Fact]
    public async Task High_color_decodes_every_encoding()
    {
        using var server = new FakeVncServer { Width = 4, Height = 3 };
        await using var r = new Running(server, _stop, highColor: true);
        await ConnectedAsync(r);
        Assert.Equal(new byte[] { 16, 16, 0, 1, 0, 31, 0, 63, 0, 31, 11, 5, 0, 0, 0, 0 }, server.PixelFormats.Take(_stop.Token));
        byte[] red = [0x00, 0xF8], green = [0xE0, 0x07], white = [0xFF, 0xFF], gray = [0x10, 0x84];
        await server.SendUpdateAsync(
            FakeVncServer.Rect(0, 0, 4, 1, 0, [.. red, .. green, .. white, .. gray]),
            server.Zrle(0, 1, 4, 1, [0, .. red, .. green, .. white, .. gray]),
            server.Zrle(0, 2, 4, 1, [2, .. red, .. white, 0b01010000]),
            FakeVncServer.Rect(0, 0, 2, 1, -239, [.. red, .. white, 0b10000000]));
        var image = await r.NextAsync() is CursorChanged cursor ? cursor.Image! : throw new InvalidOperationException("没有收到光标");
        Assert.Equal(new byte[] { 0, 0, 255, 255, 0, 0, 0, 0 }, image.Pixels);
        Assert.True(await r.NextAsync() is FrameUpdated);
        foreach (int row in new[] { 0, 1 })
            Assert.Equal((0xFF0000u, 0x00FF00u, 0xFFFFFFu, 0x848284u), (r.Pixel(0, row), r.Pixel(1, row), r.Pixel(2, row), r.Pixel(3, row)));
        Assert.Equal((0xFF0000u, 0xFFFFFFu, 0xFF0000u, 0xFFFFFFu), (r.Pixel(0, 2), r.Pixel(1, 2), r.Pixel(2, 2), r.Pixel(3, 2)));
    }

    [Fact]
    public async Task Out_of_bounds_rectangle_ends_the_session()
    {
        using var server = new FakeVncServer();
        var session = new VncSession("127.0.0.1", server.Port, new("", ""));
        var run = session.RunAsync(_stop.Token);
        await server.SendUpdateAsync(FakeVncServer.Rect(90, 0, 20, 1, 0, new byte[80]));
        Assert.Contains("越界", (await Assert.ThrowsAsync<RemoteSessionException>(() => run)).Message);
    }

    [Fact]
    public async Task Sends_pointer_wheel_and_keys()
    {
        using var server = new FakeVncServer();
        await using var r = new Running(server, _stop);
        await ConnectedAsync(r);
        r.Session.SendPointer(5, 6, RemoteButtons.Right);
        Assert.Equal((4, 5, 6), server.Pointers.Take(_stop.Token));
        r.Session.SendPointer(5, 6, RemoteButtons.None);
        Assert.Equal((0, 5, 6), server.Pointers.Take(_stop.Token));
        r.Session.SendWheel(5, 6, 0, -60); // 半格，先攒着
        r.Session.SendWheel(5, 6, 0, -60);
        Assert.Equal((16, 5, 6), server.Pointers.Take(_stop.Token));
        Assert.Equal((0, 5, 6), server.Pointers.Take(_stop.Token));

        foreach (var (input, sym) in new[] { (("KeyA", "A"), 0x41u), (("F12", "F12"), 0xffc9u), (("KeyF", "F"), 0x46u), (("", "中"), 0x01004e2du), (("MetaLeft", "Meta"), 0xffebu) })
        {
            r.Session.SendKey(new(input.Item1, input.Item2, true));
            Assert.Equal((sym, true), server.Keys.Take(_stop.Token));
        }
    }

    [Fact]
    public async Task Server_closing_reports_disconnect()
    {
        using var server = new FakeVncServer { Security = 30, Username = "x" };
        var session = new VncSession("127.0.0.1", server.Port, new("", ""));
        Assert.Contains("用户名和密码", (await Assert.ThrowsAsync<RemoteSessionException>(() => session.RunAsync(_stop.Token))).Message);
    }

    static ServerIdentity Identity(string directory, Func<CertificatePrompt, Task<bool>> confirm) =>
        new(new CertificateTrustStore(Path.Combine(directory, "certs.json")), confirm);

    [Theory]
    [InlineData("lin", "password", 262)]
    [InlineData("", "password", 261)]
    [InlineData("", "", 260)]
    public async Task Encrypts_when_the_server_has_a_certificate(string user, string password, int expected)
    {
        string directory = Directory.CreateTempSubdirectory("remoteone").FullName;
        try
        {
            for (int round = 0; round < 2; round++)
            {
                int prompts = 0;
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var server = new FakeVncServer { VeNCrypt = [258, 260, 261, 262], Username = "lin", Password = "password" };
                var session = new VncSession("127.0.0.1", server.Port, new(user, password),
                    identity: Identity(directory, _ => { prompts++; return Task.FromResult(true); }), requireEncryption: true);
                var run = session.RunAsync(stop.Token);
                await server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 100, 80, (_, _) => 0x123456));
                Assert.False(server.UpdateRequests.Take(stop.Token)); // 加密之后双向都通
                Assert.True(server.UpdateRequests.Take(stop.Token));
                Assert.Equal((expected, 1), (server.ChosenSubtype, prompts)); // 每次是新端口、新证书
                await stop.CancelAsync();
                await run;
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Untrusted_certificate_gets_no_password()
    {
        string directory = Directory.CreateTempSubdirectory("remoteone").FullName;
        using var server = new FakeVncServer { VeNCrypt = [262], Username = "lin", Password = "password" };
        var session = new VncSession("127.0.0.1", server.Port, new("lin", "password"), identity: Identity(directory, _ => Task.FromResult(false)));
        Assert.Contains("证书", (await Assert.ThrowsAsync<RemoteSessionException>(() => session.RunAsync(_stop.Token))).Message);
        await Assert.ThrowsAnyAsync<IOException>(() => server.Completion.WaitAsync(Wait)); // 服务器还没收到用户名连接就断了
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public async Task Anonymous_tls_falls_back_unless_encryption_is_required()
    {
        var identity = Identity("unused", _ => throw new InvalidOperationException("不该询问证书"));
        using var server = new FakeVncServer { VeNCrypt = [258], Security = 2, Password = "password", MaxClients = 3 };
        var strict = new VncSession("127.0.0.1", server.Port, new("", "password"), identity: identity, requireEncryption: true);
        Assert.Contains("加密", (await Assert.ThrowsAsync<RemoteSessionException>(() => strict.RunAsync(_stop.Token))).Message);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = new VncSession("127.0.0.1", server.Port, new("", "password"), identity: identity).RunAsync(stop.Token);
        Assert.False(server.UpdateRequests.Take(stop.Token));
        Assert.Equal((3, (int?)null), (server.Connections, server.ChosenSubtype));
        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Required_encryption_rejects_a_plain_server()
    {
        using var server = new FakeVncServer { Security = 2, Password = "password" };
        var session = new VncSession("127.0.0.1", server.Port, new("", "password"), requireEncryption: true);
        Assert.Contains("加密", (await Assert.ThrowsAsync<RemoteSessionException>(() => session.RunAsync(_stop.Token))).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resizes_the_remote_desktop_only_when_allowed(bool allowed)
    {
        using var server = new FakeVncServer();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var session = new VncSession("127.0.0.1", server.Port, new("", ""), resizeRemote: allowed);
        var run = session.RunAsync(stop.Token);
        Assert.False(server.UpdateRequests.Take(stop.Token));
        session.RequestResize(1600, 1200, 2); // 服务器表明支持之前先记着
        byte[] layout = [1, 0, 0, 0, /* id */ 0, 0, 0, 9, /* x y w h */ 0, 0, 0, 0, 0, 100, 0, 80, /* flags */ 0, 0, 0, 5];
        await server.SendUpdateAsync(FakeVncServer.Rect(0, 0, 100, 80, -308, layout));
        if (!allowed)
        {
            Assert.False(server.DesktopSizes.TryTake(out _, 700));
            await stop.CancelAsync();
            await run;
            return;
        }
        var (width, height, screen) = server.DesktopSizes.Take(stop.Token);
        Assert.Equal((800, 600), (width, height));
        Assert.Equal(new byte[] { 0, 0, 0, 9, 0, 0, 0, 0, 3, 32, 2, 88, 0, 0, 0, 5 }, screen);
        Assert.True(server.UpdateRequests.Take(stop.Token)); // 尺寸没变，只要增量

        await server.SendUpdateAsync(FakeVncServer.Rect(1, 3, 800, 600, -308, layout)); // 被拒绝
        Assert.True(server.UpdateRequests.Take(stop.Token));
        Assert.Equal(100, session.Framebuffer.Width);
        await server.SendUpdateAsync(FakeVncServer.Rect(1, 0, 800, 600, -308, layout));
        Assert.True(server.UpdateRequests.Take(stop.Token));
        Assert.False(server.UpdateRequests.Take(stop.Token));
        Assert.Equal((800, 600), (session.Framebuffer.Width, session.Framebuffer.Height));
        await stop.CancelAsync();
        await run;
    }
}
