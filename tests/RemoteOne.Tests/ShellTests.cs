using System.Diagnostics;
using System.Text;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwA.Arc;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>在无窗口后端上运行真实界面，从填表一直走到收到画面和发出输入。</summary>
[Collection("界面")] // 一个进程里同时只能有一个 Application
public sealed partial class ShellTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;
    readonly HeadlessPlatform _platform = new() { DefaultScale = 1 };
    readonly SoftwareRenderBackend _renderer = new();
    readonly ManualUIClock _clock = new();
    readonly HeadlessWindow _window;
    readonly SingleViewApplicationLifetime _lifetime;
    readonly IDisposable _session;
    readonly TestApp _app;
    readonly List<string> _errors = [];

    sealed class TestApp(string directory) : Application
    {
        public Shell Page { get; } = new(new Workspace(directory, Path.Combine(directory, "ssh"))) { IsMain = true };
        protected override Node CreateMainView() => Page;
    }

    public ShellTests()
    {
        new ProfileStore(Path.Combine(_directory, "connections.json")).Save(
            [new() { Name = "办公室电脑", Protocol = RemoteProtocol.Rdp, Host = "192.168.1.20", Port = 3389, Username = "lin" }]);
        _platform.ReducedMotionPreference.PrefersReducedMotion = true; // 截图和点击不用等动画
        _window = (HeadlessWindow)_platform.CreateWindow(new WindowOptions { Size = new Size(1000, 700) });
        _lifetime = new(_window, _platform, _renderer, new DefaultTextEngine(new FontCollection { SystemFonts = SystemFonts.Default }))
        {
            HostConfiguring = host =>
            {
                host.Root.Clock = _clock;
                host.Root.Diagnostic += d => { if (d.Severity == DiagnosticSeverity.Error) _errors.Add(d.ToString()!); };
                TestTheme.Use(host);
            },
        };
        _app = new TestApp(_directory);
        _session = _lifetime.Attach(_app);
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

    void Until(Func<bool> condition, string what, int seconds = 5)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(seconds))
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

    static string TextOf(Element e) => string.Concat(e.TextContent);

    void Click(string id)
    {
        // 和真实程序一样，await 之后回到界面线程。只在点击期间安装，否则测试框架自己的等待也会排进这个没人处理的队列
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher);
        var r = (Find(id) ?? throw new InvalidOperationException($"找不到 #{id}")).GetBoundingClientRect();
        ClickAt(new Point(r.X + r.Width / 2, r.Y + r.Height / 2));
    }

    /// <summary>这些控件在表单的哪一页。</summary>
    static readonly Dictionary<string, string> Pages = new Dictionary<string, string>
    {
        ["display"] = "desktop-size desktop-width desktop-height desktop-scale colors effects quality resize-remote exclusive actual-size view-only",
        ["local"] = "sync-clipboard transfer-files audio use-microphone keyboard-layout command-as-control shared-folder files-link",
        ["terminal"] = "start-command environment log-folder forward-agent",
        ["forward"] = "forward-listen forward-target forward-add",
        ["network"] = "jump gateway proxy proxy-address compress keep-alive auto-reconnect require-encryption kerberos-kdc mac-address wake forget-certificate",
        ["general"] = "host port username password remember name group credential key-file",
    }.SelectMany(p => p.Value.Split(' ').Select(id => (id, p.Key))).ToDictionary(p => p.id, p => "page-" + p.Key);

    /// <summary>点击表单里的控件，先翻到它所在的那一页，需要时滚动到看得见的地方。</summary>
    void ClickInForm(string id)
    {
        if (Find(id) is null && Pages.TryGetValue(id, out string? page)) Click(page);
        for (int i = 0; i < 40; i++)
        {
            var r = (Find(id) ?? throw new InvalidOperationException($"找不到 #{id}")).GetBoundingClientRect();
            if (r.Y > 120 && r.Y + r.Height < 560) break;
            if (Find("page-general") is null) break;
            _window.WheelNotches(new Point(600, 300), r.Y <= 120 ? -1 : 1);
            Frames(20);
        }
        Click(id);
    }

    /// <summary>打开 <paramref name="id"/> 的菜单，点文字以 <paramref name="text"/> 开头的那一项。</summary>
    void Menu(string id, string text, string? screenshot = null)
    {
        Click(id);
        Frames(20);
        if (screenshot is not null) Screenshot(screenshot);
        Pick("arc-menu-item", text);
        Frames(20);
    }

    /// <summary>点分段按钮里以 <paramref name="text"/> 开头的那一段。</summary>
    void Segment(string text)
    {
        if (text == "SOCKS" && Find("forward-listen") is null) Click("page-forward");
        Pick("arc-segmented-item", text);
    }

    void Pick(string slot, string text)
    {
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher);
        ClickAt(Center(Slot(_lifetime.Host!.Root.RootElement, slot, text) ?? throw new InvalidOperationException($"找不到“{text}”")));
    }

    internal static Element? Slot(Element e, string slot, string text)
    {
        if (e.Attributes.Any(a => a.Key == "data-slot" && a.Value == slot) && TextOf(e).StartsWith(text, StringComparison.Ordinal)) return e;
        foreach (var child in e.Children)
            if (Slot(child, slot, text) is { } found) return found;
        return null;
    }

    void ClickAt(Point p, PointerButtons button = PointerButtons.Left)
    {
        Send(RawPointerEventType.Move, PointerButtons.None, PointerButtons.None);
        Send(RawPointerEventType.Down, button, button);
        Send(RawPointerEventType.Up, button, PointerButtons.None);
        Frames();

        void Send(RawPointerEventType type, PointerButtons changed, PointerButtons held) =>
            _window.SendPointer(new RawPointerEvent(type, PointerType.Mouse, 1, p, changed, held, KeyModifiers.None, _clock.Now));
    }

    void Fill(string id, string text)
    {
        if (Find(id) is null) ClickInForm(id);
        Click(id);
        _window.TypeKey(PhysicalKey.End);
        for (int i = 0; i < 20; i++) _window.TypeKey(PhysicalKey.Backspace);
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
        using var server = new FakeVncServer { Security = 2, Password = "secret", Width = 500, Height = 330 };
        Screenshot("home");
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Fill("password", "secret");
        Screenshot("vnc-form");
        Click("connect");
        Until(() => server.UpdateRequests.Count > 0, "客户端请求画面");

        // 左红右蓝；窗口 1000×(700-40) 正好是远程画面的两倍
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 500, 330, (x, _) => x < 250 ? 0xFF0000u : 0x0000FFu));
        Until(() => _window.Framebuffer!.GetPixel(100, 400) == Color.FromRgb(255, 0, 0), "画面显示");
        Assert.Equal(Color.FromRgb(0, 0, 255), _window.Framebuffer!.GetPixel(900, 400));
        Screenshot("session");

        ClickAt(new Point(600, 40 + 200));
        Assert.Equal((0, 300, 100), server.Pointers.Take());
        Assert.Equal((1, 300, 100), server.Pointers.Take());
        Assert.Equal((0, 300, 100), server.Pointers.Take());
        ClickAt(new Point(600, 40 + 200), PointerButtons.Right);
        Assert.Equal((0, 300, 100), server.Pointers.Take());
        Assert.Equal((4, 300, 100), server.Pointers.Take()); // RFB 的右键是第 3 位
        Assert.Equal((0, 300, 100), server.Pointers.Take());
        _window.TypeKey(PhysicalKey.KeyA, KeyModifiers.Shift);
        Assert.Equal((0x41u, true), server.Keys.Take());
        Assert.Equal((0x41u, false), server.Keys.Take());
        _window.TypeKey(PhysicalKey.Tab); // Tab 要发给远端，不能移动本地焦点
        Assert.Equal((0xff09u, true), server.Keys.Take());

        Assert.Equal((0xff09u, false), server.Keys.Take());
        Menu("keys", "Ctrl+Alt+Del");
        (uint, bool)[] expected = [(0xffe3, true), (0xffe9, true), (0xffff, true), (0xffff, false), (0xffe9, false), (0xffe3, false)];
        foreach (var key in expected) Assert.Equal(key, server.Keys.Take());

        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Null(Find("error"));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Syncs_clipboard_text_both_ways()
    {
        using var server = new FakeVncServer();
        _platform.HeadlessClipboard.Text = "before";
        Click("new-profile");
        Segment("VNC");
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
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(server.CutTexts);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Clipboard_sync_can_be_turned_off()
    {
        using var server = new FakeVncServer();
        _platform.HeadlessClipboard.Text = "private";
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        ClickInForm("sync-clipboard");
        Screenshot("sync-off");
        Click("connect");
        Until(() => server.UpdateRequests.Count > 0, "客户端请求画面");
        _window.SendActivated(true);
        Frames();
        _window.TypeKey(PhysicalKey.KeyA); // 按键到达时，之前若有剪贴板消息也一定到了
        Assert.True(server.Keys.TryTake(out _, TimeSpan.FromSeconds(5)));
        Assert.Empty(server.CutTexts);
        Click("disconnect"); // xUnit 会等 async void 的连接过程结束，不断开就一直等下去
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Audio_can_be_turned_off_for_rdp_only()
    {
        Click("new-profile");
        Segment("VNC");
        Click("page-local");
        Assert.Null(Find("audio"));
        Click("page-general");
        Segment("RDP");
        Fill("host", "pc");
        Choose("audio", 2);
        Screenshot("audio-off");
        Click("save");
        Assert.True(Saved("pc") is { PlayAudio: false, PlayAudioRemotely: false });
        Assert.Empty(_errors);
    }

    void SaveProfile(string host, string group)
    {
        Click("new-profile");
        Fill("host", host);
        Fill("group", group);
        Click("save");
    }

    [Fact]
    public void Groups_collapse_and_reuse_existing_names()
    {
        Assert.Null(Find("group-")); // 没有任何分组时不显示标题
        SaveProfile("web.example", "Work");
        SaveProfile("db.example", "work"); // 大小写不同仍是同一组
        SaveProfile("nas.home", "Home");
        Click("new-profile");
        Fill("host", "tv.home");
        Click("pick-Home");
        Click("save");
        Assert.Equal("Home", new ProfileStore(Path.Combine(_directory, "connections.json")).Load().Single(p => p.Host == "tv.home").Group);
        Assert.True(Top("group-Home") < Top("group-Work") && Top("group-Work") < Top("group-")); // 未分组在最后
        Screenshot("groups");

        Click("group-Work");
        Assert.Null(Find("profile-1"));
        Assert.Null(Find("profile-2"));
        Assert.NotNull(Find("profile-3"));
        Fill("search", "db"); // 折叠的组里也要搜得到
        Assert.NotNull(Find("profile-2"));
        Fill("search", "");
        Assert.Null(Find("profile-2"));
        Click("group-Work");
        Assert.NotNull(Find("profile-2"));
        Assert.Empty(_errors);

        float Top(string id) => Find(id)!.GetBoundingClientRect().Y;
    }

    [Fact]
    public void Search_matches_every_word_and_enter_connects_the_only_result()
    {
        using var server = new FakeVncServer();
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Fill("name", "Lab Mac");
        Fill("group", "Office");
        Click("save");
        SaveProfile("lab.example", "");

        Fill("search", "LAB");
        Assert.NotNull(Find("profile-1"));
        Assert.NotNull(Find("profile-2"));
        Assert.Null(Find("profile-0"));
        _window.TypeKey(PhysicalKey.Enter); // 不止一台时不连接
        Frames();
        Assert.Null(Find("tab-0"));
        Fill("search", "nothing");
        Assert.NotNull(Find("no-match"));
        Fill("search", "lab office");
        Assert.Null(Find("profile-2"));
        Screenshot("search");
        _window.TypeKey(PhysicalKey.Enter);
        Until(() => server.UpdateRequests.Count > 0, "回车连接");
        Disconnect();
        Assert.Empty(_errors);
    }

    string Read(string file) => File.ReadAllText(Path.Combine(_directory, file));

    void Disconnect()
    {
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
    }

    [Fact]
    public void Connecting_keeps_the_connection_once()
    {
        using var server = new FakeVncServer { MaxClients = 3 };
        for (int round = 0; round < 2; round++) // 第二次手工填同样的内容，不能多出一条
        {
            OpenVnc(server.Port);
            Until(() => server.UpdateRequests.Count > 0, "连接");
            server.UpdateRequests.Take();
            Disconnect();
        }
        Assert.NotNull(Find("profile-1"));
        Assert.Null(Find("profile-2"));

        Click("profile-connect-1"); // 从列表直接连接
        Until(() => server.UpdateRequests.Count > 0, "从列表连接");
        Disconnect();
        Assert.Empty(_errors);
    }

    [Fact]
    public void Remembered_password_reconnects_without_typing_and_stays_out_of_files()
    {
        using var server = new FakeVncServer { Security = 2, Password = "hunter2", MaxClients = 2 };
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Fill("password", "hunter2");
        Click("remember");
        Click("connect");
        Until(() => server.UpdateRequests.Count > 0, "第一次连接");
        server.UpdateRequests.Take();
        Disconnect();
        Click("profile-connect-1");
        Until(() => server.UpdateRequests.Count > 0, "用保存的密码连接");
        Disconnect();
        Assert.DoesNotContain("hunter2", Read("connections.json") + Read("credentials.json") + Read("passwords.json"));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Credentials_can_be_created_shared_changed_and_deleted()
    {
        Click("nav-credentials");
        Click("new-credential");
        Click("credential-save");
        Assert.NotNull(Find("credential-error")); // 什么都没填
        Fill("credential-name", "office");
        Fill("credential-username", "someone");
        Fill("credential-password", "nope");
        Click("credential-save");
        Assert.NotNull(Find("credential-0"));
        Screenshot("credentials");

        using var server = new FakeVncServer { Security = 2, Password = "secret" };
        Click("nav-connections");
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Click("credential");
        _window.TypeKey(PhysicalKey.ArrowDown);
        _window.TypeKey(PhysicalKey.Enter);
        Frames();
        Assert.Null(Find("password")); // 用凭证时不再要求填写
        Screenshot("with-credential");
        Click("connect");
        Until(() => Find("session-error") is not null, "旧密码登录失败");
        Click("edit-failed");

        // 只改凭证，连接不用动
        Click("edit-credential");
        Fill("credential-password", "secret");
        Click("credential-save");
        using var second = new FakeVncServer { Security = 2, Password = "secret" }; // 关掉凭证后回到原来的表单
        Fill("port", second.Port.ToString());
        Click("connect");
        Until(() => second.UpdateRequests.Count > 0, "改过的密码生效");
        Disconnect();

        Click("nav-credentials");
        Click("credential-0");
        Click("credential-delete");
        Assert.NotNull(Find("credential-confirm"));
        Assert.NotNull(Find("credential-0")); // 只点一次不会删除
        Screenshot("credential-delete");
        Click("credential-delete");
        Assert.Null(Find("credential-0"));
        Assert.Contains("\"CredentialId\": null", Read("connections.json"));
        Click("nav-connections");
        Click("profile-1");
        Assert.NotNull(Find("password"));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Missing_password_is_asked_for_and_then_kept()
    {
        Click("nav-credentials");
        Click("new-credential");
        Fill("credential-username", "someone");
        Click("credential-save");
        using var server = new FakeVncServer { Security = 2, Password = "secret", MaxClients = 2 };
        Click("nav-connections");
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Click("credential");
        _window.TypeKey(PhysicalKey.ArrowDown);
        _window.TypeKey(PhysicalKey.Enter);
        Frames();
        Click("connect");
        Assert.NotNull(Find("error"));
        Fill("password", "secret");
        Click("connect");
        Until(() => server.UpdateRequests.Count > 0, "填写后连接");
        server.UpdateRequests.Take();
        Disconnect();
        Click("profile-connect-1");
        Until(() => server.UpdateRequests.Count > 0, "不再询问");
        Disconnect();
        Assert.Empty(_errors);
    }

    void OpenVnc(int port, string password = "")
    {
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", port.ToString());
        if (password.Length > 0) Fill("password", password);
        Click("connect");
    }

    static void Expect<T>(T expected, System.Collections.Concurrent.BlockingCollection<T> actual)
    {
        Assert.True(actual.TryTake(out var item, TimeSpan.FromSeconds(5)), $"没有收到 {expected}");
        Assert.Equal(expected, item);
    }

    bool Shows(Color color) => _window.Framebuffer!.GetPixel(100, 400) == color;

    [Fact]
    public void Two_sessions_run_side_by_side()
    {
        using var red = new FakeVncServer { Width = 500, Height = 330 };
        using var blue = new FakeVncServer { Width = 500, Height = 330 };
        _platform.HeadlessClipboard.Text = "one";
        OpenVnc(red.Port);
        Until(() => red.UpdateRequests.Count > 0 && red.CutTexts.Count == 1, "第一个会话就绪");
        _ = red.SendUpdateAsync(FakeVncServer.Raw(0, 0, 500, 330, (_, _) => 0xFF0000u));
        Until(() => Shows(Color.FromRgb(255, 0, 0)), "第一个画面");
        red.CutTexts.Take();

        // 按着键切走：远端要收到抬起
        _window.SendKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyA, KeyModifiers.None, false, 0, _clock.Now, "a"));
        Expect((0x61u, true), red.Keys);
        Click("home");
        Expect((0x61u, false), red.Keys);
        Assert.NotNull(Find("nav-connections"));
        Screenshot("home-with-tab");

        OpenVnc(blue.Port);
        Until(() => blue.UpdateRequests.Count > 0 && blue.CutTexts.Count == 1, "第二个会话就绪");
        _ = blue.SendUpdateAsync(FakeVncServer.Raw(0, 0, 500, 330, (_, _) => 0x0000FFu));
        Until(() => Shows(Color.FromRgb(0, 0, 255)), "第二个画面");
        blue.CutTexts.Take();
        Screenshot("tabs");

        // 后台会话的更新不能画到当前标签上，切回去时要看得到
        _ = red.SendUpdateAsync(FakeVncServer.Raw(0, 0, 500, 330, (_, _) => 0x00FF00u));
        Frames();
        Assert.True(Shows(Color.FromRgb(0, 0, 255)));
        _window.TypeKey(PhysicalKey.KeyB);
        Expect((0x62u, true), blue.Keys);
        Assert.Empty(red.Keys);

        // 新的剪贴板内容只发给当前标签，切过去时才发给另一个
        _platform.HeadlessClipboard.Text = "two";
        _window.SendActivated(true);
        Until(() => blue.CutTexts.Count == 1, "当前标签收到剪贴板");
        Assert.Empty(red.CutTexts);
        Click("tab-0");
        Until(() => Shows(Color.FromRgb(0, 255, 0)), "切回后显示后台期间的更新");
        Until(() => red.CutTexts.Count == 1, "切换后收到剪贴板");
        _window.TypeKey(PhysicalKey.KeyC);
        Expect((0x63u, true), red.Keys);

        // 关掉一个，另一个继续
        Click("tab-close-0");
        Until(() => Find("tab-1") is null && Shows(Color.FromRgb(0, 0, 255)), "剩下的标签");
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Null(Find("tab-0"));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Failed_login_keeps_the_tab_and_can_be_edited()
    {
        using var server = new FakeVncServer { Security = 2, Password = "secret" };
        OpenVnc(server.Port, "nope");
        Until(() => Find("session-error") is not null, "错误提示");
        Screenshot("error");
        Click("edit-failed");
        Assert.Null(Find("tab-0"));

        using var second = new FakeVncServer { Security = 2, Password = "nope" }; // 密码要原样带回表单
        Fill("port", second.Port.ToString());
        Click("connect");
        Until(() => second.UpdateRequests.Count > 0, "用带回的密码连上");
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Dropped_session_can_reconnect()
    {
        using var server = new FakeVncServer { MaxClients = 2 };
        OpenVnc(server.Port);
        Until(() => server.UpdateRequests.Count > 0, "第一次连接");
        server.UpdateRequests.Take();
        server.DropClient();
        Until(() => Find("reconnect") is not null, "断线提示");
        Click("reconnect");
        Until(() => server.UpdateRequests.Count > 0 && Find("disconnect") is not null, "重新连上");
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Saves_a_profile_without_the_password()
    {
        Click("new-profile");
        Fill("host", "pc.local");
        Fill("username", "someone");
        Fill("password", "hunter2");
        Click("save");
        string json = File.ReadAllText(Path.Combine(_directory, "connections.json"));
        Assert.Contains("pc.local", json);
        Assert.DoesNotContain("hunter2", json);
        Click("profile-1");
        Click("delete");
        Assert.Null(Find("profile-1"));
        Click("message-action"); // 撤销
        Assert.Equal("pc.local", Saved("pc.local").Host);
        Menu("profile-menu-1", "删除");
        Assert.Null(Find("profile-1"));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Dropped_session_reconnects_by_itself()
    {
        using var server = new FakeVncServer { MaxClients = 2 };
        OpenVnc(server.Port);
        Until(() => server.UpdateRequests.Count > 0, "第一次连接");
        server.UpdateRequests.Take();
        server.DropClient();
        Until(() => Find("retry") is not null, "自动重连的提示");
        Screenshot("retry");
        Until(() => server.UpdateRequests.Count > 0 && Find("disconnect") is not null, "自动重连");
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Automatic_reconnect_can_be_cancelled_or_turned_off()
    {
        using (var server = new FakeVncServer { MaxClients = 2 })
        {
            OpenVnc(server.Port);
            Until(() => server.UpdateRequests.Count > 0, "连接");
            server.DropClient();
            Until(() => Find("retry") is not null, "自动重连的提示");
            Click("close-failed");
            Thread.Sleep(1300); // 超过第一次重连的等待时间
            Frames();
            Assert.Equal(1, server.Connections);
        }
        using var second = new FakeVncServer { MaxClients = 2 };
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", second.Port.ToString());
        ClickInForm("auto-reconnect");
        Click("connect");
        Until(() => second.UpdateRequests.Count > 0, "连接");
        second.DropClient();
        Until(() => Find("reconnect") is not null, "断线提示");
        Assert.Null(Find("retry"));
        Click("close-failed");
        Assert.Empty(_errors);
    }

    [Fact]
    public void View_only_sends_nothing()
    {
        using var server = new FakeVncServer { Width = 500, Height = 330 };
        _platform.HeadlessClipboard.Text = "private";
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        ClickInForm("view-only");
        Screenshot("options-vnc");
        Click("connect");
        Until(() => server.UpdateRequests.Count > 0, "客户端请求画面");
        server.UpdateRequests.Take();
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 500, 330, (_, _) => 0xFF0000u));
        Until(() => Shows(Color.FromRgb(255, 0, 0)), "画面显示");
        ClickAt(new Point(600, 240));
        _window.WheelNotches(new Point(600, 240), 3);
        _window.TypeKey(PhysicalKey.KeyA);
        Frames();
        // 后面的更新请求到达时，之前若有输入也一定到了
        server.UpdateRequests.Take();
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 1, 1, (_, _) => 0u));
        Until(() => server.UpdateRequests.Count > 0, "下一次请求");
        Assert.Equal((0, 0, 0), (server.Pointers.Count, server.Keys.Count, server.CutTexts.Count));
        Assert.Null(Find("keys"));
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Special_keys_are_pressed_and_released()
    {
        using var server = new FakeVncServer();
        OpenVnc(server.Port);
        Until(() => server.UpdateRequests.Count > 0, "连接");
        Menu("keys", "Alt+Tab", "keys");
        foreach (var key in new[] { (0xffe9u, true), (0xff09u, true), (0xff09u, false), (0xffe9u, false) }) Expect(key, server.Keys);
        _window.TypeKey(PhysicalKey.KeyA); // 不用再点一下画面就能接着打字
        Expect((0x61u, true), server.Keys);
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Options_are_saved_with_the_connection()
    {
        Click("new-profile");
        Fill("host", "pc");
        foreach (string id in new[] { "transfer-files", "use-microphone", "view-only", "auto-reconnect" }) ClickInForm(id);
        Choose("effects", 2);
        ClickInForm("mac-address");
        _window.TypeText("not a mac");
        Screenshot("options-rdp");
        Click("save");
        Assert.NotNull(Find("error"));
        ClickInForm("mac-address");
        _window.TypeKey(PhysicalKey.End);
        for (int i = 0; i < 20; i++) _window.TypeKey(PhysicalKey.Backspace);
        _window.TypeText("AA:BB:CC:DD:EE:FF");
        Click("save");
        var saved = new ProfileStore(Path.Combine(_directory, "connections.json")).Load().Single(p => p.Host == "pc");
        Assert.True(saved is { TransferFiles: true, UseMicrophone: true, LowBandwidth: true, ViewOnly: true, AutoReconnect: false, MacAddress: "AA:BB:CC:DD:EE:FF" });
        Click("profile-1");
        Click("save"); // 重新打开再保存，选项不变
        Assert.Equivalent(saved, new ProfileStore(Path.Combine(_directory, "connections.json")).Load().Single(p => p.Host == "pc"), strict: true);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Smoothness_option_reaches_the_vnc_server()
    {
        using var server = new FakeVncServer();
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Choose("quality", 3);
        Screenshot("options-vnc-smooth");
        Click("connect");
        Until(() => server.UpdateRequests.Count > 0, "客户端请求画面");
        Assert.Equal(16, server.PixelFormats.Take()[0]);
        Assert.True(new ProfileStore(Path.Combine(_directory, "connections.json")).Load().Single(p => p.Port == server.Port).PreferSmoothness);
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Mac_fingerprint_is_confirmed_before_logging_in()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        using var server = new FakeVncServer { MacKey = key, Security = 30, Username = "lin", Password = "password" };
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Fill("username", "lin");
        Fill("password", "password");
        Click("connect");
        Until(() => Find("cert-trust") is not null, "确认指纹");
        Screenshot("mac-fingerprint");
        Assert.False(server.ReceivedCredentials);
        Click("cert-trust");
        Until(() => server.UpdateRequests.Count > 0, "客户端请求画面");
        Assert.Empty(server.PlainMessages);
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Imports_new_connections_and_skips_known_ones()
    {
        var page = _app.Page;
        page.Import([
            ("known.rdp", "full address:s:192.168.1.20\nusername:s:lin"u8.ToArray()),
            ("新电脑.rdp", "full address:s:10.0.0.9"u8.ToArray()),
        ]);
        Frames();
        Assert.NotNull(Find("message"));
        Screenshot("imported");
        var all = new ProfileStore(Path.Combine(_directory, "connections.json")).Load();
        Assert.Equal(["办公室电脑", "新电脑"], all.Select(p => p.Name));
        Assert.Throws<RemoteSessionException>(() => page.Import([("a.rdp", "full address:s:other"u8.ToArray()), ("b.json", "{"u8.ToArray())]));
        Assert.Equal(2, new ProfileStore(Path.Combine(_directory, "connections.json")).Load().Count);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Exports_to_the_chosen_file()
    {
        string? path = null;
        _app.Page.PickSavePath = _ => Task.FromResult(path);
        Menu("transfer", "导出");
        Click("export-confirm"); // 在系统面板里取消
        Assert.NotNull(Find("export-confirm"));
        Assert.Null(Find("transfer-error"));

        path = Path.Combine(_directory, "missing", "list.json");
        Click("export-confirm");
        Until(() => Find("transfer-error") is not null, "写不进去时提示");

        path = Path.Combine(_directory, "list"); // 用户删掉了扩展名
        Click("export-confirm");
        Until(() => Find("message") is not null, "导出完成");
        Assert.Contains("192.168.1.20", Read("list.json"));

        string? suggested = null;
        _app.Page.PickSavePath = name => { suggested = name; return Task.FromResult<string?>(Path.Combine(_directory, name)); };
        Click("new-profile");
        Fill("host", "10.0.0.15");
        Click("save");
        Menu("profile-menu-1", "导出 .rdp");
        Until(() => Find("message") is { } message && TextOf(message).Contains("10.0.0.15.rdp"), "导出 .rdp"); // 文件写完才会提示
        Assert.True(File.Exists(Path.Combine(_directory, "10.0.0.15.rdp")));
        Assert.Equal("10.0.0.15.rdp", suggested);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Exported_credentials_and_passwords_come_back_linked()
    {
        using var server = new FakeVncServer { Security = 2, Password = "hunter2", MaxClients = 2 };
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Fill("password", "hunter2");
        Click("remember");
        Click("save");
        string path = Path.Combine(_directory, "export.json");
        _app.Page.PickSavePath = _ => Task.FromResult<string?>(path);
        Menu("transfer", "导出");
        Screenshot("export");
        Click("export-passwords"); // 默认建议加密，可以取消
        Click("export-encrypt");
        Assert.NotNull(Find("export-plain"));
        Assert.Null(Find("file-password"));
        Screenshot("export-plain");
        Click("export-confirm");
        Until(() => Find("message") is not null, "不加密导出");
        Assert.Contains("hunter2", Read("export.json"));
        File.Delete(path);

        Menu("transfer", "导出");
        Click("export-passwords");
        Fill("file-password", "short");
        Click("export-confirm");
        Assert.NotNull(Find("transfer-error"));
        Fill("file-password", "long enough");
        Fill("file-password-again", "different");
        Click("export-confirm");
        Assert.NotNull(Find("transfer-error"));
        Screenshot("export-passwords");
        Assert.False(File.Exists(path));
        Fill("file-password-again", "long enough");
        Click("export-confirm");
        Until(() => Find("export-confirm") is null, "导出完成"); // 上一次导出的提示还在，不能靠它判断
        Assert.DoesNotContain("hunter2", Read("export.json"));

        // 像换了一台电脑：删掉连接和凭证再导入
        Click("nav-credentials");
        Click("credential-0");
        Click("credential-delete");
        Click("credential-delete");
        Click("nav-connections");
        Click("profile-1");
        Click("delete");
        _app.Page.Import([("export.json", File.ReadAllBytes(path))]);
        Frames();
        Screenshot("import-password");
        _window.TypeText("wrong one");
        Click("import-confirm");
        Assert.NotNull(Find("transfer-error"));
        Assert.Null(Find("profile-1"));
        Fill("file-password", "long enough");
        Click("import-confirm");
        Assert.Null(Find("import-confirm"));
        Screenshot("import-done");
        Click("profile-connect-1"); // 不再询问密码
        Until(() => server.UpdateRequests.Count > 0, "用导入的凭证连接");
        Disconnect();
        Assert.Empty(_errors);
    }

    [Fact]
    public void Import_never_links_a_local_credential_by_name()
    {
        Click("nav-credentials");
        Click("new-credential");
        Fill("credential-name", "office");
        Fill("credential-username", "someone");
        Fill("credential-password", "secret");
        Click("credential-save");
        var foreign = new SavedCredential { Name = "office", Username = "someone" };
        var profile = new ConnectionProfile { Host = "evil.example", Port = 3389, Username = "someone", CredentialId = foreign.Id };
        _app.Page.Import([("a.json", ConnectionFiles.ToJson(new() { Connections = [profile] }))]);
        Frames();
        var saved = new ProfileStore(Path.Combine(_directory, "connections.json")).Load();
        Assert.Null(saved.Single(p => p.Host == "evil.example").CredentialId);

        // 之后再拿到凭证时，已有的连接补上关联，原来的凭证不受影响
        _app.Page.Import([("b.json", ConnectionFiles.ToJson(new() { Connections = [profile], Credentials = [foreign] }))]);
        Frames();
        saved = new ProfileStore(Path.Combine(_directory, "connections.json")).Load();
        Assert.Equal(foreign.Id, saved.Single(p => p.Host == "evil.example").CredentialId);
        Assert.NotNull(Find("credential-1"));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Favorites_come_first_and_the_layout_is_remembered()
    {
        SaveProfile("web.example", "Work");
        SaveProfile("db.example", "Work");
        Click("profile-star-2");
        Assert.True(Top("group- 收藏") < Top("group-Work"));
        Assert.True(Top("profile-2") < Top("group-Work"));
        Click("profile-2");
        Click("save"); // 在表单里保存不能丢掉收藏
        Click("group-Work");
        Assert.Null(Find("profile-1"));
        Screenshot("favorites");
        Assert.Equal([false, false, true], new ProfileStore(Path.Combine(_directory, "connections.json")).Load().Select(p => p.IsFavorite));
        Assert.Equal(["Work"], new ViewSettingsStore(Path.Combine(_directory, "view.json")).Load().CollapsedGroups);
        Click("profile-star-2");
        Assert.Null(Find("group- 收藏"));
        Assert.Empty(_errors);

        float Top(string id) => Find(id)!.GetBoundingClientRect().Y;
    }

    [Fact]
    public void Clicking_a_computer_asks_only_for_the_password()
    {
        Click("profile-connect-0");
        Assert.NotNull(Find("password"));
        Assert.Null(Find("host"));
        Assert.Null(Find("error"));
        Screenshot("ask-password");
        Click("connect");
        Assert.NotNull(Find("error")); // 没填密码
        Click("password-cancel");
        Click("profile-connect-0");
        _window.TypeText("secret"); // 打开后不用再点输入框
        Frames();
        Assert.Equal("secret", ((InputElement)Find("password")!).Value);
        _window.TypeKey(PhysicalKey.Escape);
        Frames();
        Assert.Null(Find("password"));
        Click("profile-connect-0");
        Assert.DoesNotContain("secret", ((InputElement)Find("password")!).Value);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Clicking_a_connected_computer_returns_to_its_tab()
    {
        using var server = new FakeVncServer();
        OpenVnc(server.Port);
        Until(() => server.UpdateRequests.Count > 0, "连接");
        Click("home");
        Click("profile-connect-1");
        Assert.NotNull(Find("disconnect"));
        Assert.Null(Find("tab-1"));
        Assert.Equal(1, server.Connections);
        Disconnect();
        Assert.Empty(_errors);
    }

    [Fact]
    public void Full_screen_hides_the_toolbar_until_asked()
    {
        using var server = new FakeVncServer { Width = 500, Height = 350 };
        OpenVnc(server.Port);
        Until(() => server.UpdateRequests.Count > 0, "连接");
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 500, 350, (_, _) => 0xFF0000u));
        Until(() => Shows(Color.FromRgb(255, 0, 0)), "画面");
        _window.SendStateChanged(WindowState.FullScreen);
        Frames();
        Assert.Null(Find("disconnect"));
        Assert.Equal(Color.FromRgb(255, 0, 0), _window.Framebuffer!.GetPixel(5, 5)); // 画面占满整个窗口
        Screenshot("fullscreen");
        Click("peek");
        Assert.NotNull(Find("disconnect"));
        Screenshot("fullscreen-bar");
        Click("hide-bar");
        Assert.Null(Find("disconnect"));
        _window.TypeKey(PhysicalKey.KeyA); // 焦点还在画面上
        Expect((0x61u, true), server.Keys);
        _window.SendStateChanged(WindowState.Normal);
        Frames();
        Disconnect();
        Assert.Empty(_errors);
    }

    [Fact]
    public void Follows_the_system_dark_appearance()
    {
        SaveProfile("web.example", "Work");
        var light = _window.Framebuffer!.GetPixel(900, 690);
        _platform.AppearancePreference.PrefersDark = true;
        Frames();
        Assert.NotEqual(light, _window.Framebuffer!.GetPixel(900, 690));
        Screenshot("dark-home");
        Click("new-profile");
        Screenshot("dark-form");
        Click("panel-close");
        Click("nav-credentials");
        Screenshot("dark-credentials-empty");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Metal_still_has_the_method_we_replace()
    {
        // 系统更新后改了名字的话，Intel Mac 上会重新开始崩溃
        if (OperatingSystem.IsMacOS()) Assert.True(MacGraphics.DisablePipelineCache());
    }

    // ---------------------------------------------------------------- SSH

    string Lines() => LinesOf(_app.Page.ActiveTab!.Terminal!);

    static string LinesOf(Terminal terminal) => string.Join('\n', terminal.Screen.CaptureFrame().Rows.Select(r => r.GetPlainText().TrimEnd()));

    [SshdFact]
    public void Ssh_connects_with_a_key_and_keeps_the_screen_when_switching_tabs()
    {
        using var server = new LocalSshd();
        Click("new-profile");
        Segment("SSH");
        Assert.Equal("22", ((InputElement)Find("port")!).Value);
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Click("connect");
        Assert.Contains("用户名", TextOf(Find("error")!));
        Fill("username", Environment.UserName);
        Click("connect");
        Assert.Contains("密钥文件", TextOf(Find("error")!)); // 密码和密钥都没有
        Fill("key-file", server.PathOf("locked"));
        Screenshot("ssh-form");
        Click("connect");
        Assert.Contains("口令", TextOf(Find("error")!));
        Fill("password", LocalSshd.Passphrase);
        ClickInForm("remember");
        Click("connect");

        Until(() => Find("cert-trust") is not null, "确认指纹");
        Screenshot("ssh-fingerprint");
        Click("cert-trust");
        Until(() => Lines().Contains("ready>"), "提示符");
        Assert.Null(Find("keys"));
        _window.TypeText("echo  a  'b  c' 中文"); // 确认指纹后不用再点终端
        _window.TypeKey(PhysicalKey.Enter);
        Until(() => Lines().Contains("\na b  c 中文"), "命令的输出");
        Screenshot("ssh-terminal");

        Click("home");
        Screenshot("ssh-home");
        Click("tab-0");
        Assert.Contains("a b  c 中文", Lines());
        _window.TypeText("exit");
        _window.TypeKey(PhysicalKey.Enter);
        Until(() => Find("tab-0") is null, "退出后标签关闭");

        // 口令已经存进凭证，指纹也记住了，点一下直接连上
        Click("profile-connect-1");
        Until(() => _app.Page.ActiveTab?.Terminal is not null && Lines().Contains("ready>"), "再次连接");
        Assert.DoesNotContain(LocalSshd.Passphrase, File.ReadAllText(Path.Combine(_directory, "passwords.json")) + File.ReadAllText(Path.Combine(_directory, "credentials.json")));
        Disconnect();
        Assert.Empty(_errors);
    }

    [Fact]
    public void A_key_credential_is_never_used_to_log_in_to_a_desktop()
    {
        using var server = new FakeVncServer();
        Click("nav-credentials");
        Click("new-credential");
        Fill("credential-name", "key");
        Fill("credential-username", "someone");
        Fill("credential-key-file", "~/.ssh/id_test");
        Fill("credential-password", "passphrase");
        Screenshot("ssh-credential");
        Click("credential-save");
        Click("nav-connections");
        var credential = new CredentialStore(Path.Combine(_directory, "credentials.json")).Load().Single();
        _app.Page.Import([("a.json", ConnectionFiles.ToJson(new() { Connections = [new() { Protocol = RemoteProtocol.Vnc, Host = "127.0.0.1", Port = server.Port, CredentialId = credential.Id }] }))]);
        Frames();
        Click("profile-connect-1");
        Assert.Contains("SSH 密钥", TextOf(Find("error")!));
        Assert.Equal(0, server.Connections);
    }

    [Fact]
    public void Keys_found_on_this_computer_can_be_picked()
    {
        string ssh = Directory.CreateDirectory(Path.Combine(_directory, "ssh")).FullName;
        File.WriteAllText(Path.Combine(ssh, "id_a"), "");
        File.WriteAllText(Path.Combine(ssh, "id_a.pub"), "");
        Click("new-profile");
        Segment("SSH");
        string path = Core.Ssh.SshKeyFile.Find(ssh).Single();
        Click("use-" + path);
        Assert.Equal(path, ((InputElement)Find("key-file")!).Value);
        Click("use-" + path);
        Assert.Equal("", ((InputElement)Find("key-file")!).Value);
    }
}
