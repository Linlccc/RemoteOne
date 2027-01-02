using System.Text;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>主页上的设备：添加、整理、修改和删除。</summary>
public sealed class DeviceTests : UiTest
{
    static KeyModifiers Command => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    static Library Three() => new()
    {
        Devices =
        [
            new() { Name = "甲", Address = "a.example", Tags = ["公司"], Ssh = new() },
            new() { Name = "乙", Address = "b.example", Tags = ["家里"], Ssh = new() },
            new() { Name = "丙", Address = "c.example", Ssh = new() },
        ],
    };

    [Fact]
    public void Typing_an_address_finds_the_service_and_goes_in()
    {
        using var server = new FakeVncServer { MaxClients = 5 };
        Start();
        Click("omni");
        Type($"127.0.0.1:{server.Port}");
        Appears("scan-Vnc");
        Until(() => TextOf("scan-state").Contains("屏幕共享"), "认出服务");
        Shot("scan");
        Key(PhysicalKey.Enter);
        Until(() => Shell.Live is [{ Phase: LivePhase.Live }], "进去了");
        var device = Assert.Single(Saved.Devices);
        Assert.Equal(("127.0.0.1", server.Port, Way.Vnc), (device.Address, device.Vnc!.Port, device.LastWay));
        Assert.Null(device.Rdp);
        Assert.NotNull(device.LastUsed);
        Shell.Close(Shell.Live[0]);
        Frames();
        Assert.NotNull(Find("wall"));
        Assert.Empty(Errors);
    }

    [Fact]
    public void Adds_without_connecting_and_searches_as_you_type()
    {
        Start(Three());
        Click("omni");
        Type("ssh root@d.example -p 2222");
        Appears("scan-save");
        Click("scan-save");
        Until(() => Saved.Devices.Count == 4, "添加");
        Assert.Equal(("root", 2222), (Saved.Devices[3].Ssh!.Username, Saved.Devices[3].Ssh!.Port));
        Assert.Empty(Shell.Live);
        Shell.Inspect(null);
        Frames();

        Fill("omni", "乙");
        Assert.NotNull(Find("device-乙"));
        Assert.Null(Find("device-甲"));
        Click("omni-clear");
        Click("tag-公司");
        Assert.NotNull(Find("device-甲"));
        Assert.Null(Find("device-乙"));
        Assert.Empty(Errors);
    }

    [Fact]
    public void Arrow_keys_walk_the_wall()
    {
        Start(Three());
        Click("omni");
        Key(PhysicalKey.ArrowDown);
        Key(PhysicalKey.Enter, Command);
        Assert.NotNull(Shell.Inspected);
        Shell.Inspect(null);
        Frames();
        var first = Workspace.Library.Devices[0].Id;
        Key(PhysicalKey.ArrowLeft);
        Key(PhysicalKey.ArrowLeft);
        Key(PhysicalKey.Enter, Command);
        Assert.Equal(first, Shell.Inspected);
    }

    [Fact]
    public void Details_save_as_you_edit()
    {
        Start(Three());
        Menu("device-甲", "详情");
        Appears("inspector");
        Fill("device-name", "新名字");
        Key(PhysicalKey.Enter);
        Assert.Equal("新名字", Saved.Devices[0].Name);
        ClickAt(new(600, 700)); // 点空白处就关上
        Assert.Null(Find("inspector"));
        Menu("device-新名字", "详情");
        Click("tint-5");
        Assert.Equal(5, Saved.Devices[0].Tint);
        Click("inspector-pin");
        Assert.True(Saved.Devices[0].IsPinned);

        Click("has-Rdp");
        Click("way-Rdp");
        Fill("port-Rdp", "3390");
        Key(PhysicalKey.Enter);
        Choose("sound", "关");
        Choose("desktop-size", "1920");
        Choose("keyboard-layout", "英语（美国）");
        Click("view-only-Rdp");
        Assert.True(Saved.Devices[0].Rdp is { Port: 3390, Sound: SoundPlace.Off, Width: 1920, Height: 1080, KeyboardLayout: 0x409, ViewOnly: true });
        Fill("port-Rdp", "99999"); // 不对的端口不存
        Key(PhysicalKey.Enter);
        Assert.Equal(3390, Saved.Devices[0].Rdp!.Port);

        Choose("device-via", "乙");
        Assert.Equal(Saved.Devices[1].Id, Saved.Devices[0].ViaId);
        Click("has-Rdp");
        Assert.Null(Saved.Devices[0].Rdp);
        Assert.Empty(Errors);
    }

    [Fact]
    public void Ssh_details_keep_forwards_and_proxy()
    {
        Start(Three());
        Shell.Inspect(Workspace.Library.Devices[0].Id);
        Frames();
        Click("way-Shell");
        Fill("forward-listen", "8080");
        Fill("forward-target", "db:5432");
        Shot("forward");
        Click("forward-add");
        Assert.Equal(new PortForward(PortForwardKind.Local, 8080, "db", 5432), Assert.Single(Saved.Devices[0].Ssh!.Forwards));
        Click("forward-remove-8080");
        Assert.Empty(Saved.Devices[0].Ssh!.Forwards);
        Choose("proxy", "SOCKS5");
        Fill("proxy-host", "proxy.example");
        Key(PhysicalKey.Enter);
        Assert.True(Saved.Devices[0].Ssh is { Proxy: ProxyKind.Socks5, ProxyHost: "proxy.example" });
        Fill("start-command", "tmux");
        Shell.Inspect(null); // 没按回车就关上也要存下
        Frames();
        Assert.Equal("tmux", Saved.Devices[0].Ssh!.StartCommand);
        Assert.Empty(Errors);
    }

    [Fact]
    public void Deleting_can_be_undone()
    {
        Start(Three());
        Menu("device-乙", "删除");
        Assert.Equal(["甲", "丙"], Saved.Devices.Select(d => d.Name));
        Shot("deleted");
        Click(Labeled("撤销")!);
        Assert.Equal(["甲", "乙", "丙"], Saved.Devices.Select(d => d.Name));
    }

    [Fact]
    public void Several_devices_are_handled_together()
    {
        Start(Three());
        Click("device-甲", modifiers: Command);
        Click("device-丙", modifiers: Command);
        Appears("picked-bar");
        Shot("picked");
        Fill("picked-tag", "测试");
        Key(PhysicalKey.Enter);
        Assert.Equal(["甲", "丙"], Saved.Devices.Where(d => d.Tags.Contains("测试")).Select(d => d.Name));
        if (Find("picked-bar") is null) { Click("device-甲", modifiers: Command); Click("device-丙", modifiers: Command); }
        Click("picked-delete");
        Assert.Equal(["乙"], Saved.Devices.Select(d => d.Name));
        Assert.Empty(Errors);
    }

    [Fact]
    public void Dragging_a_card_changes_the_order()
    {
        Start(Three());
        string[] Order() => [.. Workspace.Library.Devices.Select(d => d.Name).OrderBy(n => The("device-" + n).GetBoundingClientRect() is var r ? r.Y * 10000 + r.X : 0)];
        string[] before = Order();
        Drag(Center(The("device-" + before[2])), Center(The("device-" + before[0])) - new Point(60, 0), () => Shot("card-drag"));
        Frames(20);
        Assert.Equal([before[2], before[0], before[1]], Order());
        Assert.Empty(Shell.Live); // 拖完不算点击
        Assert.Empty(Errors);
    }

    [Fact]
    public void Accounts_are_managed_in_settings()
    {
        Start(Three());
        Click("settings");
        Click(Slot("arc-segmented-item", "账户")!);
        Frames(20);
        Click("account-add");
        Shot("account-card");
        Fill("account-username", "lin");
        Fill("account-password", "secret");
        Click("account-ok");
        var account = Assert.Single(Saved.Accounts);
        Assert.Equal("secret", new PasswordStore(Path.Combine(Folder, "passwords.json"), Path.Combine(Folder, "passwords.key")).Get(account.Id));
        Assert.DoesNotContain("secret", File.ReadAllText(Path.Combine(Folder, "library.json")));
        Click("account-delete-lin");
        Click("confirm-ok");
        Assert.Empty(Saved.Accounts);
        Assert.Null(Find("confirm-ok"));
        Assert.Empty(Errors);
    }

    [Fact]
    public void Exports_and_imports_with_a_password()
    {
        Start(Three() with { Accounts = [new() { Username = "lin" }] });
        string path = Path.Combine(Folder, "out.json");
        Shell.PickSavePath = _ => Task.FromResult<string?>(path);
        Click("settings");
        Click(Slot("arc-segmented-item", "搬家")!);
        Frames(20);
        Click("export");
        Click("export-passwords");
        Assert.NotNull(Find("export-password")); // 带密码时建议加密
        Shot("export-card");
        Fill("export-password", "file password");
        Fill("export-again", "other");
        Click("export-ok");
        Assert.NotNull(Find("export-error"));
        Fill("export-again", "file password");
        Click("export-ok");
        Until(() => File.Exists(path), "写出文件");
        Assert.DoesNotContain("a.example", File.ReadAllText(path));

        foreach (var device in Workspace.Library.Devices.ToList()) Workspace.Delete([device.Id]);
        Do(() => Shell.Import([("out.json", File.ReadAllBytes(path))]));
        Fill("unlock-password", "wrong password");
        Click("unlock-ok");
        Assert.NotNull(Find("unlock-error"));
        Fill("unlock-password", "file password");
        Click("unlock-ok");
        Assert.Equal(3, Saved.Devices.Count);
        Assert.Empty(Errors);
    }

    [Fact]
    public void First_run_brings_the_old_connections_along()
    {
        File.WriteAllText(Path.Combine(Folder, "connections.json"), """[{ "Id": "11111111-1111-1111-1111-111111111111", "Name": "老电脑", "Protocol": "Rdp", "Host": "pc", "Port": 3389 }]""");
        string before = File.ReadAllText(Path.Combine(Folder, "connections.json"));
        Open();
        Assert.NotNull(Find("device-老电脑"));
        Assert.Equal("pc", Saved.Devices.Single().Address);
        Assert.Equal(before, File.ReadAllText(Path.Combine(Folder, "connections.json")));
        Assert.Empty(Errors);
    }
}
