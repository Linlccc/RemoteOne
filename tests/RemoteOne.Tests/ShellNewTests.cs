using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>主页、命令面板、快捷键和设置。</summary>
public sealed partial class ShellTests
{
    ViewSettings View => new ViewSettingsStore(Path.Combine(_directory, "view.json")).Load();

    static KeyModifiers MainKey => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    void Press(PhysicalKey key, KeyModifiers modifiers = KeyModifiers.None)
    {
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher);
        _window.TypeKey(key, modifiers);
        Frames(10);
    }

    [Fact]
    public void An_address_in_the_search_box_connects_directly()
    {
        using var server = new FakeVncServer { Width = 500, Height = 330 };
        Fill("search", "192.168.7.7");
        Assert.NotNull(Find("quick-rdp"));
        Assert.NotNull(Find("quick-ssh"));
        Screenshot("quick");
        Fill("search", $"vnc://127.0.0.1:{server.Port}");
        Assert.Null(Find("quick-rdp"));
        _window.TypeKey(PhysicalKey.Enter);
        Until(() => server.UpdateRequests.Count > 0, "直接连接");
        Assert.Equal("127.0.0.1", Saved("127.0.0.1").Host); // 连过的留在列表里
        Assert.Contains(Saved("127.0.0.1").Id, View.LastUsed.Keys);
        Disconnect();
        Click("nav-recent");
        Assert.NotNull(Find("profile-1"));
        Assert.Null(Find("profile-0"));
        Assert.Empty(_errors);
    }

    [Fact]
    public void The_palette_finds_computers_tabs_and_commands()
    {
        using var server = new FakeVncServer { Width = 500, Height = 330 };
        OpenVnc(server, "设计部的 Mac");
        Press(PhysicalKey.KeyK, KeyModifiers.Control | KeyModifiers.Alt); // 看着画面时也能打开
        Assert.NotNull(Find("palette"));
        Screenshot("palette");
        _window.TypeText("办公室");
        Frames();
        Assert.Contains("办公室电脑", TextOf(Find("palette-0")!));
        Screenshot("palette-search");
        Press(PhysicalKey.Enter);
        Assert.Null(Find("palette"));
        Assert.NotNull(Find("password")); // 没有保存密码
        Press(PhysicalKey.Escape);
        Assert.Null(Find("password"));

        Press(PhysicalKey.KeyK, KeyModifiers.Control | KeyModifiers.Alt);
        Press(PhysicalKey.Escape);
        Assert.Null(Find("palette"));
        while (server.Keys.TryTake(out _)) { }
        _window.TypeKey(PhysicalKey.KeyA); // 焦点回到画面
        Expect((0x61u, true), server.Keys);
        Assert.Empty(_errors);
        Disconnect();
    }

    [Fact]
    public void Shortcuts_switch_tabs_but_leave_other_keys_to_the_remote()
    {
        using FakeVncServer first = new(), second = new();
        OpenVnc(first, "甲");
        Click("home");
        OpenVnc(second, "乙");
        const KeyModifiers anywhere = KeyModifiers.Control | KeyModifiers.Alt;
        Press(PhysicalKey.ArrowLeft, anywhere);
        Assert.Same(_app.Page.Tabs[0], _app.Page.ActiveTab);
        Press(PhysicalKey.ArrowLeft, anywhere);
        Assert.NotNull(Find("nav-connections"));
        Press(PhysicalKey.ArrowLeft, anywhere);
        Assert.Same(_app.Page.Tabs[1], _app.Page.ActiveTab);

        while (second.Keys.TryTake(out _)) { }
        Press(PhysicalKey.KeyN, KeyModifiers.Control); // 远端要用，不能在本机打开表单
        Assert.Null(Find("host"));
        Assert.True(second.Keys.TryTake(out _, 2000));
        Click("home");
        Press(PhysicalKey.KeyN, MainKey);
        Assert.NotNull(Find("host"));
        Press(PhysicalKey.Escape);
        Assert.Null(Find("host"));
        for (int i = 0; i < 2; i++) Click("tab-close-0");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Home_shows_live_pictures_cards_and_menus()
    {
        using FakeVncServer server = new() { Width = 500, Height = 330 };
        Import([.. new[] { "文件服务器", "构建机", "一个名字非常非常长、怎么都放不下的电脑，用来看会不会挤坏旁边的内容" }.Select((n, i) =>
            new ConnectionProfile { Name = n, Host = $"10.0.0.{i + 1}", Port = 22, Protocol = RemoteProtocol.Ssh, Username = "dev", Group = i < 2 ? "机房" : "" })]);
        OpenVnc(server, "会议室的 Mac");
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 500, 330, (x, _) => x < 250 ? 0xFF0000u : 0x0000FFu));
        Until(() => Shows(Color.FromRgb(255, 0, 0)), "画面");
        Click("home");
        Frames(20);
        var r = Find("live-0")!.GetBoundingClientRect();
        Assert.Equal(Color.FromRgb(255, 0, 0), _window.Framebuffer!.GetPixel((int)r.X + 30, (int)r.Y + 50)); // 缩略图
        Assert.Equal(Color.FromRgb(0, 0, 255), _window.Framebuffer!.GetPixel((int)r.X + 140, (int)r.Y + 50));
        Screenshot("home-list");

        Click("toggle-layout");
        Assert.True(View.ShowsCards);
        Frames(20);
        Screenshot("home-cards");
        ClickAt(Center(Find("profile-connect-1")!), PointerButtons.Right);
        Frames(20);
        Screenshot("home-menu");
        Pick("arc-menu-item", "复制一份");
        Assert.Contains(Profiles.Load(), p => p.Name == "文件服务器 副本" && p.Host == "10.0.0.1");
        Click("live-0");
        Assert.NotNull(Find("disconnect"));
        Disconnect();
        Assert.Null(Find("live-0"));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Appearance_and_terminal_settings_are_kept()
    {
        Click("nav-settings");
        Screenshot("settings");
        var light = _window.Framebuffer!.GetPixel(500, 690);
        Pick("arc-segmented-item", "深色");
        Assert.Equal(AppearanceMode.Dark, View.Appearance);
        Assert.NotEqual(light, _window.Framebuffer!.GetPixel(500, 690));
        Screenshot("settings-dark");
        _platform.AppearancePreference.PrefersDark = true; // 选了固定的外观就不再跟着系统走
        Pick("arc-segmented-item", "浅色");
        Frames();
        Assert.Equal(light, _window.Framebuffer!.GetPixel(500, 690));
        Click("closes-without-asking");
        Assert.True(View.ClosesWithoutAsking);
        Click("settings-font-larger");
        Assert.Equal(15, View.TerminalFontSize);
        Assert.Empty(_errors);
    }

    [Fact]
    public void A_connection_that_hangs_can_be_cancelled()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start(); // 接受连接但什么都不说
        OpenVnc(((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
        Until(() => Find("connecting") is not null, "正在连接");
        Screenshot("connecting");
        Click("cancel-connecting");
        Assert.Empty(_app.Page.Tabs);
        listener.Stop();
        Assert.Empty(_errors);
    }

    [Fact]
    public void Everything_fits_in_the_smallest_window()
    {
        _window.Resize(new Size(720, 480), 1);
        Frames(10);
        Screenshot("small-home");
        Click("new-profile");
        var save = Find("connect")!.GetBoundingClientRect();
        Assert.True(save.X + save.Width <= 720 && save.Y + save.Height <= 480, save.ToString());
        Screenshot("small-form");
        Assert.Empty(_errors);
    }

    [Fact]
    public void The_empty_list_explains_what_to_do()
    {
        Menu("profile-menu-0", "删除", "row-menu");
        Assert.NotNull(Find("add-first"));
        Screenshot("empty");
        Click("message-action");
        Assert.NotNull(Find("profile-0"));
        Assert.Empty(_errors);
    }
}
