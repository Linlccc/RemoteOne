using AwAUI;
using AwAUI.Platform;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>把每个画面都打开一遍，确认不出错；设置了截图文件夹时留下图片给人看。</summary>
public sealed class LookTests : UiTest
{
    static Library Sample()
    {
        var account = new Account { Username = "lin", Name = "家里" };
        var key = new Account { Username = "deploy", KeyFile = "~/.ssh/id_ed25519" };
        Device office = new() { Name = "办公室", Address = "192.0.2.20", Tags = ["公司"], System = SystemKind.Windows, Tint = 0, IsPinned = true, Rdp = new(), Ssh = new(), LastUsed = DateTimeOffset.Now.AddMinutes(-20), AccountId = account.Id };
        Device mac = new() { Name = "客厅 Mac", Address = "192.0.2.31", Tags = ["家里"], System = SystemKind.Mac, Tint = 1, Vnc = new(), Ssh = new(), LastUsed = DateTimeOffset.Now.AddHours(-5) };
        return new()
        {
            Accounts = [account, key],
            Devices =
            [
                office, mac,
                new() { Name = "构建机", Address = "build.example", Tags = ["公司"], System = SystemKind.Linux, Tint = 2, Ssh = new(), LastUsed = DateTimeOffset.Now.AddDays(-1), AccountId = key.Id },
                new() { Name = "网站", Address = "web.example", Tags = ["线上"], System = SystemKind.Linux, Tint = 3, Ssh = new(), LastUsed = DateTimeOffset.Now.AddDays(-3) },
                new() { Name = "数据库", Address = "db.example", Tags = ["线上"], System = SystemKind.Linux, Tint = 4, Ssh = new() },
                new() { Name = "测试 Windows", Address = "192.0.2.77", Tags = ["公司"], System = SystemKind.Windows, Tint = 5, Rdp = new() },
                new() { Name = "树莓派", Address = "pi.home", Tags = ["家里"], System = SystemKind.Linux, Tint = 6, Ssh = new(), Vnc = new() },
            ],
            Scenes = [new() { Name = "上班", Layout = new() { IsVertical = true, First = new() { DeviceId = office.Id, Way = Way.Rdp }, Second = new() { DeviceId = mac.Id, Way = Way.Shell } } }],
        };
    }

    [Fact]
    public void Every_page_opens_without_errors()
    {
        Start(Sample());
        Shot("wall");
        var office = Workspace.Library.Devices[0];
        Hover(Center(The($"cell-{office.Id}")));
        Shot("wall-hover");
        Shell.Inspect(office.Id);
        Frames(20);
        Shot("inspector");
        Shell.Inspect(null);
        Key(PhysicalKey.KeyK, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);
        Frames(10);
        Shot("finder");
        Key(PhysicalKey.Escape);
        Shell.Show(Page.Settings);
        Frames(10);
        Shot("settings");
        foreach (string tab in new[] { "命令行", "账户", "搬家", "快捷键" })
        {
            Click(Slot("arc-segmented-item", tab)!);
            Frames(20);
            Shot("settings-" + tab);
        }
        Shell.Show(Page.Wall);
        Shell.SetAppearance(p => p with { Appearance = AppearanceMode.Dark });
        Frames(10);
        Shot("wall-dark");
        foreach (string way in new[] { "Rdp", "Vnc", "Shell" })
        {
            Shell.Inspect(office.Id);
            Frames(10);
            if (way == "Vnc") Click("has-Vnc");
            Click("way-" + way);
            Frames(20);
            Shot("inspector-" + way);
            Shell.Inspect(null);
            Frames(10);
        }
        Assert.Empty(Errors);
    }

    [Fact]
    public void Empty_start_invites_an_address()
    {
        Start();
        Shot("empty");
        Assert.Empty(Errors);
    }
}
