using System.Text;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>远程桌面和命令行：输入、剪贴板、登录、控制中心和快捷键。</summary>
public sealed class SessionTests : UiTest
{
    void OpenVnc(FakeVncServer server, Func<VncWay, VncWay>? change = null, string name = "电脑")
    {
        VncWay way = new() { Port = server.Port };
        Start(new() { Devices = [new() { Name = name, Address = "127.0.0.1", Vnc = change?.Invoke(way) ?? way }] });
        Click("device-" + name);
        Until(() => server.UpdateRequests.Count > 0 && Shell.Live is [{ Phase: LivePhase.Live }], "连上");
    }

    void CloseAll()
    {
        foreach (var session in Shell.Live.ToList()) Shell.Close(session);
        Frames();
        Assert.Empty(Errors);
    }

    [Fact]
    public void Shows_the_desktop_and_forwards_input()
    {
        using var server = new FakeVncServer { Width = 576, Height = 400 }; // 正好是画面区域的一半
        OpenVnc(server);
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 576, 400, (x, _) => x < 288 ? 0xFF0000u : 0x0000FFu));
        Until(() => PixelAt(300, 400) == Color.FromRgb(255, 0, 0), "画面显示");
        Assert.Equal(Color.FromRgb(0, 0, 255), PixelAt(1000, 400));
        while (server.Pointers.TryTake(out _)) { }

        ClickAt(new(88 + 600, 200));
        Assert.Equal((0, 300, 100), server.Pointers.Take());
        Assert.Equal((1, 300, 100), server.Pointers.Take());
        Assert.Equal((0, 300, 100), server.Pointers.Take());
        ClickAt(new(88 + 600, 200), PointerButtons.Right);
        Assert.Equal((0, 300, 100), server.Pointers.Take());
        Assert.Equal((4, 300, 100), server.Pointers.Take()); // RFB 的右键是第 3 位
        Assert.Equal((0, 300, 100), server.Pointers.Take());
        Key(PhysicalKey.KeyA, KeyModifiers.Shift);
        Assert.Equal((0x41u, true), server.Keys.Take());
        Assert.Equal((0x41u, false), server.Keys.Take());
        Key(PhysicalKey.Tab); // Tab 要发给远端，不能移动本地焦点
        Assert.Equal((0xff09u, true), server.Keys.Take());
        Assert.Equal((0xff09u, false), server.Keys.Take());

        Click("controls");
        Click("key-ctrl-alt-del");
        foreach (var key in new (uint, bool)[] { (0xffe3, true), (0xffe9, true), (0xffff, true), (0xffff, false), (0xffe9, false), (0xffe3, false) }) Assert.Equal(key, server.Keys.Take());
        Assert.False(Shell.HasControls);
        Key(PhysicalKey.KeyB); // 键盘又回到了远端
        Assert.Equal((0x62u, true), server.Keys.Take());
        CloseAll();
    }

    [Fact]
    public void Clipboard_text_goes_both_ways()
    {
        using var server = new FakeVncServer();
        Platform.HeadlessClipboard.Text = "before";
        OpenVnc(server);
        Until(() => server.CutTexts.Count > 0, "连接后发送本地剪贴板");
        Assert.Equal("before", Encoding.Latin1.GetString(server.CutTexts.Take().Body));
        _ = server.SendCutTextAsync("from remote"u8.ToArray());
        Until(() => Platform.HeadlessClipboard.Text == "from remote", "收到远端剪贴板");
        Window.SendActivated(true); // 刚收到的内容不能再发回去
        Platform.HeadlessClipboard.Text = "copied elsewhere";
        Window.SendActivated(true);
        Until(() => server.CutTexts.Count > 0, "切回窗口后发送新内容");
        Assert.Equal("copied elsewhere", Encoding.Latin1.GetString(server.CutTexts.Take().Body));
        CloseAll();
    }

    [Fact]
    public void View_only_sends_nothing()
    {
        using var server = new FakeVncServer();
        Platform.HeadlessClipboard.Text = "private";
        OpenVnc(server, w => w with { ViewOnly = true });
        Key(PhysicalKey.KeyA);
        ClickAt(new(600, 400));
        Click("controls");
        Assert.Null(Find("key-win"));
        Assert.Null(Find("type-clipboard"));
        Assert.Empty(server.Keys);
        Assert.Empty(server.Pointers);
        Assert.Empty(server.CutTexts);
        CloseAll();
    }

    [Fact]
    public void A_remembered_login_goes_straight_in_next_time()
    {
        using var server = new FakeVncServer { MaxClients = 6, Security = 2, Password = "secret" };
        Start(new() { Devices = [new() { Name = "电脑", Address = "127.0.0.1", Vnc = new() { Port = server.Port } }] });
        Click("device-电脑");
        Appears("login-password");
        Assert.Null(Find("login-error"));
        Fill("login-password", "wrong");
        Key(PhysicalKey.Enter);
        Appears("login-error");
        Assert.Empty(Saved.Accounts); // 没登录成功的不记
        Fill("login-password", "secret");
        Key(PhysicalKey.Enter);
        Until(() => Shell.Live[0].Phase == LivePhase.Live, "登录");
        Assert.Equal(Assert.Single(Saved.Accounts).Id, Saved.Devices[0].AccountFor(Way.Vnc));
        Shell.Close(Shell.Live[0]);
        Frames();
        Click("device-电脑");
        Until(() => Shell.Live is [{ Phase: LivePhase.Live }], "直接登录");
        CloseAll();
    }

    [Fact]
    public void A_login_can_be_used_just_once()
    {
        using var server = new FakeVncServer { MaxClients = 3, Security = 2, Password = "secret" };
        Start(new() { Devices = [new() { Name = "电脑", Address = "127.0.0.1", Vnc = new() { Port = server.Port } }] });
        Click("device-电脑");
        Appears("login-password");
        Click("remember");
        Fill("login-password", "secret");
        Click("login");
        Until(() => Shell.Live[0].Phase == LivePhase.Live, "登录");
        Assert.Empty(Saved.Accounts);
        CloseAll();
    }

    [Fact]
    public void Reconnects_by_itself_and_shows_why_it_stopped()
    {
        using var server = new FakeVncServer { MaxClients = 4 };
        OpenVnc(server);
        server.DropClient();
        Appears("retry");
        Shot("gate-retry");
        Assert.NotEmpty(TextOf("session-error"));
        Click("reconnect");
        Until(() => Shell.Live[0].Phase == LivePhase.Live, "重新连上");
        CloseAll();
    }

    [Fact]
    public void Last_picture_stays_on_the_card_and_can_be_forgotten()
    {
        using var server = new FakeVncServer { Width = 400, Height = 300 };
        OpenVnc(server);
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 400, 300, (_, _) => 0x00FF00u));
        Until(() => PixelAt(600, 400) == Color.FromRgb(0, 255, 0), "画面显示");
        var id = Workspace.Library.Devices[0].Id;
        CloseAll();
        Until(() => Workspace.Pictures.Get(id) is not null, "留下画面");
        Shot("wall-picture");
        Assert.NotEqual(new byte[] { 0x89, (byte)'P' }, File.ReadAllBytes(Directory.GetFiles(Path.Combine(Folder, "pictures")).Single())[..2]); // 加密过的
        Click("settings");
        Click("keeps-pictures");
        Assert.False(Directory.Exists(Path.Combine(Folder, "pictures")));
        Assert.Null(Workspace.Pictures.Get(id));
    }

    [Fact]
    public void Shortcuts_and_the_finder_reach_everything()
    {
        using var server = new FakeVncServer();
        OpenVnc(server);
        while (server.Keys.TryTake(out _)) { }
        Shortcut(PhysicalKey.KeyJ);
        Assert.True(Shell.HasControls);
        Shortcut(PhysicalKey.KeyJ);
        Assert.False(Shell.HasControls);
        Shortcut(PhysicalKey.KeyK);
        Type("主页");
        Key(PhysicalKey.Enter);
        Assert.Equal(Page.Wall, Shell.ShownPage);
        Shortcut(PhysicalKey.KeyH);
        Assert.Same(Shell.Live[0], Shell.Shown);
        Assert.DoesNotContain(server.Keys, k => k.Keysym is 'j' or 'k' or 'h'); // 快捷键不发给远端
        CloseAll();
    }

    [SshdFact]
    public void Command_line_asks_about_the_server_then_remembers_it()
    {
        using var server = new LocalSshd();
        Start(new() { Devices = [new() { Name = "服务器", Address = "127.0.0.1", Ssh = new() { Port = server.Port, Username = Environment.UserName } }] });
        File.Copy(server.PathOf("locked"), Path.Combine(Folder, "ssh", "id_locked"));
        File.Copy(server.PathOf("locked.pub"), Path.Combine(Folder, "ssh", "id_locked.pub"));
        Click("device-服务器");
        Appears("login-password");
        Click("use-key");
        Shot("gate-key");
        Click("key-id_locked");
        Fill("login-password", LocalSshd.Passphrase);
        Click("login");
        Appears("fingerprint");
        Assert.Contains(server.Fingerprint, TextOf("fingerprint"));
        Click("cert-trust");
        Until(() => Shell.Live.Count == 1 && ScreenOf(Shell.Live[0]).Contains("ready>"), "提示符");
        Type("echo $((40+2))");
        Key(PhysicalKey.Enter);
        Until(() => ScreenOf(Shell.Live[0]).Contains("\n42"), "执行命令");
        var account = Assert.Single(Saved.Accounts);
        Assert.EndsWith("id_locked", account.KeyFile);

        // 查找
        Do(Shell.OpenSearch);
        Type("42");
        Until(() => TextOf("terminal-search-count").Contains('1'), "找到");
        Key(PhysicalKey.Escape);
        Assert.Null(Find("terminal-search-text"));

        // 多行粘贴先问
        Do(() => Shell.Live[0].PasteText("echo one\necho two\n"));
        Appears("paste-ok");
        Shot("paste");
        Click("paste-ok");
        Until(() => ScreenOf(Shell.Live[0]).Contains("\none"), "第一行");
        Key(PhysicalKey.Enter); // 最后一行留给用户按回车，键盘也回到了命令行
        Until(() => ScreenOf(Shell.Live[0]).Contains("\ntwo"), "粘贴执行");

        // 远端退出后自己关掉
        Type("exit");
        Key(PhysicalKey.Enter);
        Until(() => Shell.Live.Count == 0, "会话关闭");
        Assert.NotNull(Find("wall"));

        Click("device-服务器");
        Until(() => Shell.Live is [{ Phase: LivePhase.Live }], "第二次不用再填也不用再确认");
        CloseAll();
    }

    [SshdFact]
    public void Devices_behind_a_server_are_reached_through_it()
    {
        using LocalSshd gate = new();
        using var inner = new FakeVncServer { MaxClients = 3 };
        Account account = new() { Username = Environment.UserName, KeyFile = gate.PathOf("ed25519") };
        Device server = new() { Name = "门口", Address = "127.0.0.1", AccountId = account.Id, Ssh = new() { Port = gate.Port } };
        Start(new() { Accounts = [account], Devices = [server, new() { Name = "里面", Address = "127.0.0.1", ViaId = server.Id, Vnc = new() { Port = inner.Port } }] });
        Click("device-里面");
        Appears("cert-trust");
        Click("cert-trust");
        Until(() => Shell.Live[0].Phase == LivePhase.Live, "经由 SSH 连上");
        CloseAll();
    }
}
