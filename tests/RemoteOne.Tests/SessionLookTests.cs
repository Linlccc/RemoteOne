using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>各种会话画面：登录、连接中、远程桌面、命令行、文件、分屏和控制中心。</summary>
public sealed class SessionLookTests : UiTest
{
    [Fact]
    public void Desktop_login_screen_and_controls()
    {
        using var server = new FakeVncServer { MaxClients = 5, Security = 2, Password = "secret", Width = 1152, Height = 800 };
        Device mac = new() { Name = "客厅 Mac", Address = "127.0.0.1", System = SystemKind.Mac, Tint = 1, Vnc = new() { Port = server.Port } };
        Start(new() { Devices = [mac], Accounts = [new() { Username = "lin" }] });
        Click("device-客厅 Mac");
        Appears("login-password");
        Shot("gate-login");
        Fill("login-password", "wrong");
        Click("login");
        Appears("login-error");
        Shot("gate-error");
        Fill("login-password", "secret");
        Click("login");
        Until(() => server.UpdateRequests.Count > 0, "请求画面");
        _ = server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 1152, 800, (x, y) => (uint)((x * 255 / 1152) << 16 | (y * 200 / 800) << 8 | 120)));
        Until(() => PixelAt(1000, 400) != Color.FromRgb(0, 0, 0), "画面显示");
        Frames(20);
        Shot("desktop");
        Shell.ToggleControls();
        Frames(20);
        Shot("controls-desktop");
        Shell.CloseControls();
        Shell.Show(Page.Wall);
        Frames(20);
        Shot("wall-live");
        Assert.Empty(Errors);
        Shell.Close(Shell.Live[0]);
        Frames();
    }

    [SshdFact]
    public void Terminal_files_and_split()
    {
        using var server = new LocalSshd();
        var account = new Account { Username = Environment.UserName, KeyFile = server.PathOf("ed25519") };
        Device build = new() { Name = "构建机", Address = "127.0.0.1", System = SystemKind.Linux, Tint = 2, AccountId = account.Id, Ssh = new() { Port = server.Port } };
        Start(new() { Devices = [build], Accounts = [account] }, new() { ChecksPresence = false, Snippets = [new("磁盘", "df -h")] });
        Click("device-构建机");
        Appears("cert-trust");
        Shot("gate-trust");
        Click("cert-trust");
        Until(() => Shell.Live[0].Phase == LivePhase.Live, "登录");
        Until(() => ScreenOf(Shell.Live[0]).Contains("ready>"), "提示符");
        Type("ls -la");
        Key(PhysicalKey.Enter);
        Until(() => ScreenOf(Shell.Live[0]).Contains("stranger.pub"), "输出");
        Shot("terminal");
        Shell.ToggleControls();
        Frames(20);
        Shot("controls-terminal");
        Shell.CloseControls();
        Do(() => Shell.OpenFilesBeside(Shell.Live[0]));
        Appears("files-list");
        Frames(20);
        Shot("split");
        Assert.Empty(Errors);
        foreach (var session in Shell.Live.ToList()) Shell.Close(session);
        Frames();
    }
}
