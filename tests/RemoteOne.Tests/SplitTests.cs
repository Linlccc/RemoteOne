using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>轨道上的小画面：排序、分屏、现场和同时输入。</summary>
public sealed class SplitTests : UiTest
{
    void OpenVnc(params (string Name, FakeVncServer Server)[] servers)
    {
        Start(new() { Devices = [.. servers.Select(s => new Device { Name = s.Name, Address = "127.0.0.1", Vnc = new() { Port = s.Server.Port } })] });
        foreach (var (name, server) in servers)
        {
            if (Shell.Shown is not null) Click("home");
            Click("device-" + name);
            Until(() => server.UpdateRequests.Count > 0, "连上");
        }
    }

    List<Element> Panes() => [.. The("panes").Children.Where(c => c.Id?.StartsWith("pane-") == true)];

    void CloseAll()
    {
        Do(() => { foreach (var session in Shell.Live.ToList()) Shell.Close(session); });
        Assert.Empty(Errors);
    }

    [Fact]
    public void Thumbnails_are_dragged_into_split_panes()
    {
        using FakeVncServer first = new() { MaxClients = 3 }, second = new() { MaxClients = 3 };
        OpenVnc(("左边", first), ("右边", second));
        var area = The("panes").GetBoundingClientRect();
        Point middle = new(area.X + 60, area.Y + area.Height / 2);
        Drag(Center(The("thumb-1")), middle, () => // 拖正在看的，和旁边的并排
        {
            Assert.NotNull(Find("split-preview"));
            Shot("drag-split");
            Key(PhysicalKey.Escape); // 放弃
            Assert.Null(Find("split-preview"));
        });
        Assert.Single(Panes());

        Drag(Center(The("thumb-0")), middle);
        Assert.Equal(2, Panes().Count);
        Assert.Same(Shell.Live[0], Shell.Shown);
        Assert.Equal(area.Width / 2, Panes()[0].GetBoundingClientRect().Width, 1f);
        Shot("split-desktops");

        // 键盘跟着点到的那一格走
        while (first.Keys.TryTake(out _)) { }
        Key(PhysicalKey.KeyA);
        Assert.True(first.Keys.TryTake(out _, 2000));
        Click("thumb-1");
        Assert.Equal(2, Panes().Count);
        while (second.Keys.TryTake(out _)) { }
        Key(PhysicalKey.KeyB);
        Assert.True(second.Keys.TryTake(out var key, 2000));
        Assert.Equal(0x62u, key.Keysym);
        ClickAt(new(area.X + area.Width / 4, area.Y + area.Height / 2));
        Assert.Same(Shell.Live[0], Shell.Shown);

        // 拖分隔线
        Drag(new(area.X + area.Width / 2, area.Y + area.Height / 2), new(area.X + area.Width / 4, area.Y + area.Height / 2));
        Assert.Equal(area.Width / 4, Panes()[0].GetBoundingClientRect().Width, 2f);

        // 存成现场，全部关掉后一点就照样打开
        Menu("thumb-0", "把这样的摆法存为现场");
        Assert.Equal("左边 + 右边", Assert.Single(Saved.Scenes).Name);
        CloseAll();
        Shot("wall-scene");
        Click("scene-左边 + 右边");
        Until(() => Shell.Live.Count == 2 && Shell.Live.TrueForAll(s => s.Phase == LivePhase.Live), "全部连上");
        Assert.Equal(area.Width / 4, Panes()[0].GetBoundingClientRect().Width, 2f);

        // 关掉一个，另一个占满
        Do(() => Shell.Close(Shell.Live[0]));
        Assert.Equal(area.Width, Assert.Single(Panes()).GetBoundingClientRect().Width);
        CloseAll();
    }

    [Fact]
    public void Thumbnails_are_sorted_and_escape_restores_them()
    {
        using FakeVncServer first = new(), second = new();
        OpenVnc(("甲", first), ("乙", second));
        string[] Names() => [.. Shell.Live.Select(s => s.Title)];
        Point to = Center(The("thumb-1")) + new Point(0, 30);
        Drag(Center(The("thumb-0")), to, () =>
        {
            Assert.Equal(["乙", "甲"], Names());
            Shot("drag-thumb");
            Key(PhysicalKey.Escape);
        });
        Assert.Equal(["甲", "乙"], Names());
        Assert.Equal("乙", Shell.Shown!.Title); // 拖完不算点击
        Drag(Center(The("thumb-0")), to);
        Assert.Equal(["乙", "甲"], Names());
        Shortcut(PhysicalKey.ArrowDown);
        Assert.Equal("甲", Shell.Shown!.Title);
        CloseAll();
    }

    [SshdFact]
    public void Split_command_lines_can_be_typed_into_together()
    {
        using var server = new LocalSshd();
        Account account = new() { Username = Environment.UserName, KeyFile = server.PathOf("ed25519") };
        Start(new() { Accounts = [account], Devices = [new() { Name = "服务器", Address = "127.0.0.1", AccountId = account.Id, Ssh = new() { Port = server.Port } }] });
        Click("device-服务器");
        Appears("cert-trust");
        Click("cert-trust");
        Until(() => ScreenOf(Shell.Live[0]).Contains("ready>"), "提示符");
        Menu("thumb-0", "再开一个");
        Until(() => Shell.Live.Count == 2 && ScreenOf(Shell.Live[1]).Contains("ready>"), "第二个");
        Do(() => Shell.Split(Shell.Live[1], Shell.Live[0], PaneSide.Bottom));
        Click("controls");
        Click("toggle-broadcast");
        Assert.NotNull(Find("broadcast-note"));
        Shell.CloseControls();
        Frames();
        Type("echo $((20+3))");
        Key(PhysicalKey.Enter);
        Until(() => Shell.Live.TrueForAll(s => ScreenOf(s).Contains("\n23")), "两边都执行");
        Shot("broadcast");
        CloseAll();
    }
}
