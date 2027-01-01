using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>工具栏“更多”里的功能，以及各协议新增的选项。</summary>
public sealed partial class MainPageTests
{
    ConnectionProfile Saved(string host) => Profiles.Load().Single(p => p.Host == host);

    /// <summary>在下拉框里往下选 <paramref name="steps"/> 项。</summary>
    void Choose(string id, int steps)
    {
        ClickInForm(id);
        for (int i = 0; i < steps; i++) _window.TypeKey(PhysicalKey.ArrowDown);
        _window.TypeKey(PhysicalKey.Enter);
        Frames(20);
    }

    void FillInForm(string id, string text)
    {
        ClickInForm(id);
        _window.TypeText(text);
        Frames();
    }

    [Fact]
    public void Rdp_options_are_saved()
    {
        Click("new-profile");
        Fill("host", "pc");
        ClickInForm("more-options");
        Choose("desktop-size", 30); // 最后一项是自定义
        FillInForm("desktop-width", "1920");
        Click("save");
        Assert.NotNull(Find("error")); // 没填高
        FillInForm("desktop-height", "1234");
        Choose("desktop-scale", 3);
        Choose("keyboard-layout", 1);
        Choose("audio", 1);
        Choose("effects", 1);
        Choose("colors", 1);
        bool canShare = RemoteOne.Core.Rdp.RdpSession.CanShareFolder;
        if (canShare) FillInForm("shared-folder", "/tmp/share");
        ClickInForm("actual-size");
        Screenshot("options-rdp-new");
        Click("save");
        var saved = Saved("pc");
        Assert.True(saved is
        {
            DesktopWidth: 1920, DesktopHeight: 1234, DesktopScale: 150, KeyboardLayout: 0x804, PlayAudio: false, PlayAudioRemotely: true, FullEffects: true, LowBandwidth: false,
            ActualSize: true, Quality: PictureQuality.Fast,
        } && saved.SharedFolder == (canShare ? "/tmp/share" : ""), saved.ToString());
        Click("profile-1");
        Click("save"); // 重新打开再保存，选项不变
        Assert.Equivalent(saved, Saved("pc"), strict: true);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Ssh_options_are_saved()
    {
        Click("new-profile");
        Click("protocol-ssh");
        Fill("host", "box");
        ClickInForm("more-options");
        Choose("proxy", 1);
        Click("save");
        Assert.NotNull(Find("error")); // 选了代理却没填地址
        FillInForm("proxy-address", "127.0.0.1:1080");
        FillInForm("start-command", "tmux");
        FillInForm("environment", "A=1; B=2");
        FillInForm("keep-alive", "40");
        FillInForm("log-folder", "/tmp/logs");
        ClickInForm("compress");
        Screenshot("options-ssh-new");
        Click("save");
        var saved = Saved("box");
        Assert.True(saved is
        {
            Proxy: ProxyKind.Socks5, ProxyHost: "127.0.0.1", ProxyPort: 1080, StartCommand: "tmux", Environment: "A=1; B=2", KeepAliveSeconds: 40, LogFolder: "/tmp/logs", Compress: true,
        }, saved.ToString());
        Assert.Empty(_errors);
    }

    [Fact]
    public void Screenshot_info_typing_and_duplicate_work_from_the_menu()
    {
        using var server = new FakeVncServer { MaxClients = 2, Width = 500, Height = 328 };
        OpenVnc(server.Port);
        Until(() => server.UpdateRequests.Count > 0, "连接");
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 500, 328, (x, _) => x < 250 ? 0xFF0000u : 0x0000FFu));
        Until(() => _window.Framebuffer!.GetPixel(100, 400) == Color.FromRgb(255, 0, 0), "画面显示");

        Click("more-keys");
        Screenshot("menu-vnc");
        string path = Path.Combine(_directory, "shot.png");
        _app.Page.PickSavePath = name => { Assert.EndsWith(".png", name); return Task.FromResult<string?>(path); };
        Click("screenshot");
        Until(() => File.Exists(path) && new FileInfo(path).Length > 0, "保存截图");
        using (var image = AwAUI.Imaging.PngCodec.Decode(File.ReadAllBytes(path)))
            Assert.Equal((500, 328, Color.FromRgb(255, 0, 0), Color.FromRgb(0, 0, 255)), (image.Width, image.Height, image.GetPixel(0, 0), image.GetPixel(499, 327)));

        Click("more-keys");
        Click("toggle-info");
        Until(() => Find("session-info") is { } info && TextOf(info).Contains("500 × 328"), "连接信息");
        Screenshot("session-info");

        _platform.HeadlessClipboard.Text = "a中\n";
        while (server.Keys.TryTake(out _)) { }
        Click("more-keys");
        Click("type-clipboard");
        foreach (var key in new[] { (0x61u, true), (0x61u, false), (0x01004e2du, true), (0x01004e2du, false), (0xff0du, true), (0xff0du, false) }) Expect(key, server.Keys);

        // 原始大小：500×328 的画面在中间，不放大
        Click("more-keys");
        Click("toggle-actual-size");
        Frames();
        Screenshot("actual-size");
        Assert.NotEqual(Color.FromRgb(255, 0, 0), _window.Framebuffer!.GetPixel(100, 400));
        Assert.Equal(Color.FromRgb(255, 0, 0), _window.Framebuffer!.GetPixel(300, 400));

        Click("more-keys");
        Click("duplicate");
        Assert.Equal(2, _app.Page.Tabs.Count);
        Click("disconnect");
        Until(() => _app.Page.Tabs.Count == 1, "关掉新开的");
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Actual_size_pans_with_the_mouse()
    {
        using var server = new FakeVncServer { Width = 2000, Height = 328 };
        OpenVnc(server.Port);
        Until(() => server.UpdateRequests.Count > 0, "连接");
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 2000, 328, (x, _) => x < 1000 ? 0xFF0000u : 0x0000FFu));
        Until(() => _window.Framebuffer!.GetPixel(100, 370) == Color.FromRgb(255, 0, 0), "画面显示");
        Click("more-keys");
        Click("toggle-actual-size");
        ClickAt(new Point(995, 372)); // 最右边
        Assert.Equal(Color.FromRgb(0, 0, 255), _window.Framebuffer!.GetPixel(10, 372));
        ClickAt(new Point(5, 372));
        Assert.Equal(Color.FromRgb(255, 0, 0), _window.Framebuffer!.GetPixel(990, 372));
        Until(() => server.Pointers.Any(p => p is { Mask: 1, X: 1995 }), "收到 1995 处的点击");
        Until(() => server.Pointers.Any(p => p is { Mask: 1, X: 5 }), "收到 5 处的点击");
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [SshdFact]
    public void Terminal_look_snippets_and_broadcast()
    {
        using var server = new LocalSshd();
        OpenSsh(server);
        Click("more-keys");
        Screenshot("menu-ssh");
        Click("open-look");
        Choose("terminal-theme", 4);
        Until(() => _app.Page.ActiveTerminal!.Screen.Palette.Background is { R: 0x28, G: 0x2a, B: 0x36 }, "换配色");
        Choose("terminal-cursor", 2);
        Choose("terminal-scrollback", 1);
        Click("copy-on-select");
        Screenshot("terminal-look");
        var look = new ViewSettingsStore(Path.Combine(_directory, "view.json")).Load().Terminal;
        Assert.Equal(new TerminalLook { Theme = "dracula", Cursor = TerminalCursor.Bar, Scrollback = 50_000, CopyOnSelect = true }, look);
        Click("close-look");

        Click("more-keys");
        Click("open-snippets");
        Fill("snippet-command", "echo snip$((1+1))");
        Click("snippet-add");
        Screenshot("snippets");
        Click("snippet-0");
        Until(() => Lines().Contains("snip2"), "执行常用命令");
        Assert.Equal("echo snip$((1+1))", Assert.Single(new ViewSettingsStore(Path.Combine(_directory, "view.json")).Load().Snippets).Command);
        Click("close-snippets");

        // 再开一个，并排后同时输入
        var first = _app.Page.ActiveTerminal!;
        Click("more-keys");
        Click("duplicate");
        Until(() => _app.Page.ActiveTerminal is { } second && second != first && Lines().Contains("ready>"), "第二个连上");
        _app.Page.Split(_app.Page.Tabs[1], _app.Page.Tabs[0], PaneSide.Right);
        Frames(20);
        Click("more-keys");
        Click("toggle-broadcast");
        Assert.NotNull(Find("broadcast-note"));
        _window.TypeText("echo both$((1+2))");
        _window.TypeKey(PhysicalKey.Enter);
        Until(() => Lines().Contains("both3") && LinesOf(first).Contains("both3"), "两边都执行");
        Screenshot("broadcast");
        Assert.Empty(_errors);
    }

    [SshdFact]
    public void Web_links_open_in_the_browser_and_other_links_do_not()
    {
        using var server = new LocalSshd();
        OpenSsh(server);
        _window.TypeText("clear; echo '(https://example.com/a).'; printf '\\e]8;;https://example.com/b\\e\\\\here\\e]8;;\\e\\\\\\n\\e]8;;file:///etc/hosts\\e\\\\here\\e]8;;\\e\\\\\\n'");
        _window.TypeKey(PhysicalKey.Enter);
        Until(() => Lines().StartsWith("(https://example.com/a).\nhere\nhere\n"), "输出链接");
        foreach (var modifier in new[] { KeyModifiers.None, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control })
            foreach (float y in new[] { 61f, 79f, 97f }) // 前三行
                foreach (var type in new[] { RawPointerEventType.Move, RawPointerEventType.Down, RawPointerEventType.Up })
                {
                    var button = type == RawPointerEventType.Move ? PointerButtons.None : PointerButtons.Left;
                    _window.SendPointer(new RawPointerEvent(type, PointerType.Mouse, 1, new Point(30, y), button, type == RawPointerEventType.Down ? button : PointerButtons.None, modifier, _clock.Now));
                    Frames();
                }
        Assert.Equal(["https://example.com/a", "https://example.com/b"], _platform.HeadlessLauncher.LaunchUriCalls.Select(u => u.ToString()));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Wrapped_addresses_are_joined()
    {
        using var screen = new AwA.Arc.Terminal.ManagedVtBackend(20, 5, 100);
        screen.Feed("中 https://example.com/abcdefg?x=1，好\r\nhttp://b.cn");
        var frame = screen.CaptureFrame();
        Assert.Equal("https://example.com/abcdefg?x=1", TerminalScreen.FindUrl(frame, 0, 10));
        Assert.Equal("https://example.com/abcdefg?x=1", TerminalScreen.FindUrl(frame, 1, 2));
        Assert.Null(TerminalScreen.FindUrl(frame, 0, 0));
        Assert.Null(TerminalScreen.FindUrl(frame, 1, 18));
        Assert.Equal("http://b.cn", TerminalScreen.FindUrl(frame, 2, 0));
        Assert.Null(TerminalScreen.FindUrl(frame, 9, 0));
    }

    [Fact]
    public async Task Login_questions_are_answered_in_a_dialog()
    {
        using var server = new FakeVncServer();
        OpenVnc(server.Port);
        Until(() => server.UpdateRequests.Count > 0, "连接");
        var answer = _app.Page.ActiveTab!.AskQuestionsAsync(new("lin@host", "请打开验证器", [new("Verification code:", false), new("Name:", true)]));
        Until(() => Find("answer-0") is not null, "出现提问");
        Assert.Contains("请打开验证器", TextOf(Find("question-instruction")!));
        _window.TypeText("123456"); // 打开就能直接输入
        Fill("answer-1", "x");
        Screenshot("questions");
        Click("answer-ok");
        string[]? given = await answer;
        Assert.Equal(["123456", "x"], given!);
        Assert.Null(Find("answer-0"));
        answer = _app.Page.ActiveTab!.AskQuestionsAsync(new("lin@host", "", [new("Code:", false)]));
        Until(() => Find("answer-0") is not null, "再次提问");
        Click("disconnect");
        Until(() => answer.IsCompleted, "断开时不再等");
        Assert.Null(await answer);
        Assert.Empty(_errors);
    }
}
