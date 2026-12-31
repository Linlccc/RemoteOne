using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>SSH 的界面，连真实的 sshd。</summary>
public sealed partial class MainPageTests
{
    HeadlessStorageProvider Storage => _platform.HeadlessStorageProvider;

    ProfileStore Profiles => new(Path.Combine(_directory, "connections.json"));

    static ConnectionProfile SshProfile(LocalSshd server, string name) => new()
    {
        Name = name, Protocol = RemoteProtocol.Ssh, Host = "127.0.0.1", Port = server.Port, Username = Environment.UserName, KeyFile = server.PathOf("ed25519"),
    };

    /// <summary>新建一条连到 <paramref name="server"/> 的连接并等到命令行出现。</summary>
    void OpenSsh(LocalSshd server)
    {
        Click("new-profile");
        Click("protocol-ssh");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Fill("username", Environment.UserName);
        TypePath("key-file", server.PathOf("ed25519"));
        Click("connect");
        Until(() => Find("cert-trust") is not null, "询问指纹");
        Click("cert-trust");
        Until(() => _app.Page.ActiveTerminal is not null && Lines().Contains("ready>"), "连上");
    }

    void TypePath(string id, string path)
    {
        Click(id);
        _window.TypeText(path);
        Frames();
    }

    [SshdFact]
    public void File_panel_browses_uploads_downloads_and_deletes()
    {
        using var server = new LocalSshd();
        Directory.CreateDirectory(server.PathOf("docs"));
        File.WriteAllText(server.PathOf("notes.txt"), "from server");
        OpenSsh(server);
        Click("toggle-files");
        Until(() => Find("file-notes.txt") is not null, "列出文件");
        Screenshot("files");

        // 下载
        Click("file-notes.txt");
        var folder = Storage.CreateTempFolder("saved");
        Storage.EnqueueOpenFolder(folder);
        Click("files-download");
        string saved = Path.Combine(folder.Path!, "notes.txt");
        Until(() => File.Exists(saved) && Find("transfers-clear") is not null, "下载完成");
        Assert.Equal("from server", File.ReadAllText(saved));

        // 进入文件夹再上传；第二次同名要先问
        var r = Find("file-docs")!.GetBoundingClientRect();
        using (AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher))
        {
            var center = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            ClickAt(center);
            ClickAt(center);
        }
        Until(() => Find("file-notes.txt") is null && Find("files-upload") is not null, "进入文件夹");
        string local = Path.Combine(_directory, "上传.txt");
        File.WriteAllText(local, "one");
        Drop(local);
        Until(() => Find("file-上传.txt") is not null, "上传完成");
        Assert.Equal("one", File.ReadAllText(Path.Combine(server.PathOf("docs"), "上传.txt")));
        File.WriteAllText(local, "two!");
        Drop(local);
        Until(() => Find("files-overwrite") is not null, "询问覆盖");
        Screenshot("files-overwrite");
        Assert.Equal("one", File.ReadAllText(Path.Combine(server.PathOf("docs"), "上传.txt")));
        Click("files-overwrite-ok");
        Until(() => File.ReadAllText(Path.Combine(server.PathOf("docs"), "上传.txt")) == "two!", "覆盖");

        // 新建、改名、删除
        Click("files-new-folder");
        Fill("files-name", "new");
        Click("files-name-ok");
        Until(() => Find("file-new") is not null, "新建文件夹");
        Click("file-new");
        Click("files-rename");
        Fill("files-name", "renamed");
        Click("files-name-ok");
        Until(() => Find("file-renamed") is not null, "改名");
        Click("file-renamed");
        Click("files-delete");
        Assert.True(Directory.Exists(Path.Combine(server.PathOf("docs"), "renamed")));
        Click("files-delete-ok");
        Until(() => Find("file-renamed") is null, "删除");
        Assert.False(Directory.Exists(Path.Combine(server.PathOf("docs"), "renamed")));

        // 断线重连后回到原来的文件夹
        server.DropConnections();
        Until(() => Find("files") is null, "断开后收起");
        Until(() => Find("file-上传.txt") is not null, "重连后照原样打开", 15);
        Click("toggle-files");
        Assert.Null(Find("files"));
        Click("disconnect");
        Assert.Empty(_errors);

        void Drop(string path)
        {
            using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher);
            var list = Find("files")!.GetBoundingClientRect();
            var file = Storage.TryGetFileFromPathAsync(path).GetAwaiter().GetResult()!;
            var center = new Point(list.X + list.Width / 2, list.Y + list.Height / 2);
            var data = new DataTransfer { Files = [file] };
            _window.SendDragEnter(data, center, DragDropEffects.Copy, KeyModifiers.None);
            _window.SendDrop(data, center, DragDropEffects.Copy, KeyModifiers.None);
            Frames();
        }
    }

    [SshdFact]
    public void Terminal_text_can_be_searched_and_resized()
    {
        using var server = new LocalSshd();
        OpenSsh(server);
        _window.TypeText("printf 'nee''dle %s\\n' 1 2 3");
        _window.TypeKey(PhysicalKey.Enter);
        Frames(30);
        Thread.Sleep(300);
        Frames(30);
        var main = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        _window.TypeKey(PhysicalKey.KeyF, OperatingSystem.IsMacOS() ? main : main | KeyModifiers.Shift);
        Frames();
        Assert.NotNull(Find("terminal-search-text"));
        _window.TypeText("needle");
        Until(() => TextOf(Find("terminal-search-count")!).EndsWith("/ 3"), "找到 3 处");
        string first = TextOf(Find("terminal-search-count")!);
        Screenshot("terminal-search");
        Click("search-previous");
        Assert.NotEqual(first, TextOf(Find("terminal-search-count")!));
        _window.TypeKey(PhysicalKey.Escape);
        Frames();
        Assert.Null(Find("terminal-search-text"));

        Click("terminal-search");
        Click("new-tab");
        Click("tab-0");
        Assert.Null(Find("terminal-search-text")); // 换了标签就收起

        _window.TypeKey(PhysicalKey.Equal, main);
        _window.TypeKey(PhysicalKey.Equal, main);
        Frames();
        Click("font-larger");
        Assert.Equal(17, new ViewSettingsStore(Path.Combine(_directory, "view.json")).Load().TerminalFontSize);
        Screenshot("terminal-large");
        Assert.StartsWith("ready> printf", Lines()); // 内容还在原来的位置
        _window.TypeKey(PhysicalKey.Digit0, main);
        Frames();
        Assert.Equal(14, new ViewSettingsStore(Path.Combine(_directory, "view.json")).Load().TerminalFontSize);
        Click("disconnect");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Port_forwards_are_checked_and_saved()
    {
        Click("new-profile");
        Click("protocol-ssh");
        Fill("host", "server");
        ClickInForm("more-options");
        ClickInForm("forward-listen");
        _window.TypeText("8080");
        ClickInForm("forward-target");
        _window.TypeText("nas:80");
        ClickInForm("forward-add");
        ClickInForm("forward-listen");
        _window.TypeText("99999");
        Click("save");
        Frames();
        Assert.Contains("端口转发", TextOf(Find("error")!));
        ClickInForm("forward-dynamic");
        ClickInForm("forward-listen");
        _window.TypeKey(PhysicalKey.End);
        for (int i = 0; i < 5; i++) _window.TypeKey(PhysicalKey.Backspace);
        _window.TypeText("1080");
        Frames();
        Screenshot("ssh-options");
        Click("save"); // 没点“添加”也要算上
        PortForward[] expected = [new(PortForwardKind.Local, 8080, "nas", 80), new(PortForwardKind.Dynamic, 1080)];
        Assert.Equal(expected, Profiles.Load().Single(p => p.Host == "server").Forwards);
        Assert.Empty(_errors);
    }

    [SshdFact]
    public void Connects_through_a_saved_jump_host()
    {
        using LocalSshd jump = new(), server = new();
        var first = SshProfile(jump, "跳板");
        var second = SshProfile(server, "内网") with { JumpId = first.Id };
        var loop = SshProfile(server, "绕圈") with { Id = Guid.NewGuid() };
        loop = loop with { JumpId = loop.Id };
        Import([first, second, loop, SshProfile(server, "失效") with { Port = 1, JumpId = Guid.NewGuid() }]);
        var stored = Profiles.Load();
        Assert.Equal(stored.Single(p => p.Name == "跳板").Id, stored.Single(p => p.Name == "内网").JumpId);
        Assert.Null(stored.Single(p => p.Name == "失效").JumpId);

        Click($"profile-connect-{stored.FindIndex(p => p.Name == "内网")}");
        for (int i = 0; i < 2; i++) // 跳板机和目标的指纹各确认一次
        {
            Until(() => Find("cert-trust") is not null, "询问指纹");
            Click("cert-trust");
        }
        Until(() => _app.Page.ActiveTerminal is not null && Lines().Contains("ready>"), "连上");
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    void Import(List<ConnectionProfile> connections)
    {
        var file = Storage.CreateTempFile("in.json", ConnectionFiles.ToJson(new ExportPackage { Connections = connections }));
        Storage.EnqueueOpenFiles(file);
        Click("import");
        Until(() => Find("message") is not null, "导入完成");
    }
}
