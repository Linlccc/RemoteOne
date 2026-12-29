using System.Diagnostics;
using System.Text;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>在无窗口后端上运行真实界面，从填表一直走到收到画面和发出输入。</summary>
public sealed class MainPageTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;
    readonly HeadlessPlatform _platform = new() { DefaultScale = 1 };
    readonly SoftwareRenderBackend _renderer = new();
    readonly ManualUIClock _clock = new();
    readonly HeadlessWindow _window;
    readonly SingleViewApplicationLifetime _lifetime;
    readonly IDisposable _session;
    readonly List<string> _errors = [];

    sealed class TestApp(string directory) : Application
    {
        protected override Node CreateMainView() => new MainPage { DataDirectory = directory };
    }

    public MainPageTests()
    {
        new ProfileStore(Path.Combine(_directory, "connections.json")).Save(
            [new() { Name = "办公室电脑", Protocol = RemoteProtocol.Rdp, Host = "192.168.1.20", Port = 3389, Username = "lin" }]);
        _window = (HeadlessWindow)_platform.CreateWindow(new WindowOptions { Size = new Size(1000, 700) });
        _lifetime = new(_window, _platform, _renderer, new DefaultTextEngine(new FontCollection { SystemFonts = SystemFonts.Default }))
        {
            HostConfiguring = host =>
            {
                host.Root.Clock = _clock;
                host.Root.Diagnostic += d => { if (d.Severity == DiagnosticSeverity.Error) _errors.Add(d.ToString()!); };
                host.UseFluentTheme();
            },
        };
        _session = _lifetime.Attach(new TestApp(_directory));
        Frames();
    }

    public void Dispose()
    {
        _session.Dispose();
        _renderer.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    void Frames(int count = 6)
    {
        for (int i = 0; i < count; i++)
        {
            _clock.Advance(_platform.FrameInterval);
            _platform.RunFrame();
        }
    }

    void Until(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(5))
            {
                Screenshot("timeout");
                Assert.Fail($"等待超时：{what}\n{string.Join('\n', _errors)}");
            }
            Frames(1);
            Thread.Sleep(5);
        }
        Frames();
    }

    Element? Find(string id) => Search(_lifetime.Host!.Root.RootElement, id);

    static Element? Search(Element e, string id)
    {
        if (e.Id == id) return e;
        foreach (var child in e.Children)
            if (Search(child, id) is { } found) return found;
        return null;
    }

    void Click(string id)
    {
        var r = (Find(id) ?? throw new InvalidOperationException($"找不到 #{id}")).GetBoundingClientRect();
        ClickAt(new Point(r.X + r.Width / 2, r.Y + r.Height / 2));
    }

    void ClickAt(Point p)
    {
        Send(RawPointerEventType.Move, PointerButtons.None, PointerButtons.None);
        Send(RawPointerEventType.Down, PointerButtons.Left, PointerButtons.Left);
        Send(RawPointerEventType.Up, PointerButtons.Left, PointerButtons.None);
        Frames();

        void Send(RawPointerEventType type, PointerButtons changed, PointerButtons held) =>
            _window.SendPointer(new RawPointerEvent(type, PointerType.Mouse, 1, p, changed, held, KeyModifiers.None, _clock.Now));
    }

    void Fill(string id, string text)
    {
        Click(id);
        _window.TypeKey(PhysicalKey.End);
        for (int i = 0; i < 8; i++) _window.TypeKey(PhysicalKey.Backspace);
        _window.TypeText(text);
        Frames();
    }

    /// <summary>设置 REMOTEONE_SCREENSHOTS 时保存截图，方便人工查看。</summary>
    void Screenshot(string name)
    {
        if (Environment.GetEnvironmentVariable("REMOTEONE_SCREENSHOTS") is { Length: > 0 } dir)
            PngCodec.Save(_window.Framebuffer!, Path.Combine(dir, name + ".png"));
    }

    [Fact]
    public void Connects_shows_the_desktop_and_forwards_input()
    {
        using var server = new FakeVncServer { Security = 2, Password = "secret", Width = 500, Height = 328 };
        Screenshot("home");
        Click("protocol-vnc");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Fill("password", "secret");
        Screenshot("vnc-form");
        Click("connect");
        Until(() => server.UpdateRequests.Count > 0, "客户端请求画面");

        // 左红右蓝；窗口 1000×(700-44) 正好是远程画面的两倍
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 500, 328, (x, _) => x < 250 ? 0xFF0000u : 0x0000FFu));
        Until(() => _window.Framebuffer!.GetPixel(100, 400) == Color.FromRgb(255, 0, 0), "画面显示");
        Assert.Equal(Color.FromRgb(0, 0, 255), _window.Framebuffer!.GetPixel(900, 400));
        Screenshot("session");

        ClickAt(new Point(600, 44 + 200));
        Assert.Equal((0, 300, 100), server.Pointers.Take());
        Assert.Equal((1, 300, 100), server.Pointers.Take());
        Assert.Equal((0, 300, 100), server.Pointers.Take());
        _window.TypeKey(PhysicalKey.KeyA, KeyModifiers.Shift);
        Assert.Equal((0x41u, true), server.Keys.Take());
        Assert.Equal((0x41u, false), server.Keys.Take());
        _window.TypeKey(PhysicalKey.Tab); // Tab 要发给远端，不能移动本地焦点
        Assert.Equal((0xff09u, true), server.Keys.Take());

        Click("disconnect");
        Until(() => Find("connect") is not null, "返回主页");
        Assert.Null(Find("error"));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Syncs_clipboard_text_both_ways()
    {
        using var server = new FakeVncServer();
        _platform.HeadlessClipboard.Text = "before";
        Click("protocol-vnc");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Click("connect");
        Until(() => server.CutTexts.Count > 0, "连接后发送本地剪贴板");
        Assert.Equal("before", Encoding.Latin1.GetString(server.CutTexts.Take().Body));

        _ = server.SendCutTextAsync("from remote"u8.ToArray());
        Until(() => _platform.HeadlessClipboard.Text == "from remote", "收到远端剪贴板");
        _window.SendActivated(true); // 刚收到的内容不能再发回去
        _platform.HeadlessClipboard.Text = "copied elsewhere";
        _window.SendActivated(true);
        Until(() => server.CutTexts.Count > 0, "切回窗口后发送新内容");
        Assert.Equal("copied elsewhere", Encoding.Latin1.GetString(server.CutTexts.Take().Body));
        Click("disconnect");
        Until(() => Find("connect") is not null, "返回主页");
        Assert.Empty(server.CutTexts);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Clipboard_sync_can_be_turned_off()
    {
        using var server = new FakeVncServer();
        _platform.HeadlessClipboard.Text = "private";
        Click("protocol-vnc");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Click("sync-clipboard");
        Screenshot("sync-off");
        Click("connect");
        Until(() => server.UpdateRequests.Count > 0, "客户端请求画面");
        _window.SendActivated(true);
        Frames();
        _window.TypeKey(PhysicalKey.KeyA); // 按键到达时，之前若有剪贴板消息也一定到了
        Assert.True(server.Keys.TryTake(out _, TimeSpan.FromSeconds(5)));
        Assert.Empty(server.CutTexts);
        Click("disconnect"); // xUnit 会等 async void 的连接过程结束，不断开就一直等下去
        Until(() => Find("connect") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Failed_login_returns_to_the_form_with_the_reason()
    {
        using var server = new FakeVncServer { Security = 2, Password = "secret" };
        Click("protocol-vnc");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Fill("password", "nope");
        Click("connect");
        Until(() => Find("error") is not null, "错误提示");
        Screenshot("error");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Saves_a_profile_without_the_password()
    {
        Fill("host", "pc.local");
        Fill("username", "someone");
        Fill("password", "hunter2");
        Click("save");
        string json = File.ReadAllText(Path.Combine(_directory, "connections.json"));
        Assert.Contains("pc.local", json);
        Assert.DoesNotContain("hunter2", json);
        Assert.NotNull(Find("delete"));
        Assert.Empty(_errors);
    }
}
