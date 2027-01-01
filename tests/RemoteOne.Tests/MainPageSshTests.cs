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

        void Drop(string path) => DropOn("files", path);
    }

    static Point Center(Element e)
    {
        var r = e.GetBoundingClientRect();
        return new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    DataTransfer Dropped(string path) => Directory.Exists(path)
        ? new() { Uris = [new Uri(path)] }
        : new() { Files = [Storage.TryGetFileFromPathAsync(path).GetAwaiter().GetResult()!] };

    /// <summary>把本机的文件拖到控件中间，返回悬停时显示的效果。</summary>
    DragDropEffects DropOn(string id, string path, string? hovering = null)
    {
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher);
        var center = Center(Find(id)!);
        var data = Dropped(path);
        _window.SendDragEnter(data, center, DragDropEffects.Copy, KeyModifiers.None);
        var effect = _window.SendDragOver(data, center, DragDropEffects.Copy, KeyModifiers.None);
        Frames();
        if (hovering is not null) Screenshot(hovering);
        _window.SendDrop(data, center, DragDropEffects.Copy, KeyModifiers.None);
        Frames();
        return effect;
    }

    [SshdFact]
    public void Files_dropped_on_the_terminal_or_a_folder_are_uploaded()
    {
        using var server = new LocalSshd();
        string docs = server.PathOf("docs"), local = Path.Combine(_directory, "a.txt");
        Directory.CreateDirectory(docs);
        File.WriteAllText(local, "one");
        OpenSsh(server);
        Assert.Equal(DragDropEffects.Copy, DropOn("terminal", local, "drop-terminal")); // 面板还没打开
        Assert.Null(Find("drop-hint"));
        Until(() => Find("file-a.txt") is not null, "打开面板并上传");
        Assert.Equal("one", File.ReadAllText(server.PathOf("a.txt")));

        DropOn("file-docs", local, "drop-folder");
        Until(() => File.Exists(Path.Combine(docs, "a.txt")) && File.ReadAllText(Path.Combine(docs, "a.txt")) == "one", "传进文件夹");
        Assert.NotNull(Find("file-docs")); // 留在原来的目录
        File.WriteAllText(local, "two!");
        DropOn("file-docs", local);
        Until(() => Find("files-overwrite") is not null, "文件夹里有同名文件时询问");
        Assert.Contains("docs", TextOf(Find("files-overwrite")!));
        Click("files-overwrite-ok");
        Until(() => File.ReadAllText(Path.Combine(docs, "a.txt")) == "two!", "覆盖");
        Assert.Equal("one", File.ReadAllText(server.PathOf("a.txt")));

        DropOn("terminal", local);
        Until(() => Find("files-overwrite") is not null, "当前目录有同名文件时询问");
        Click("files-overwrite-cancel");
        Assert.Equal("one", File.ReadAllText(server.PathOf("a.txt")));
        Click("disconnect");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Connection_files_dropped_on_the_list_are_imported()
    {
        string rdp = Path.Combine(_directory, "新电脑.RDP"), other = Path.Combine(_directory, "a.txt");
        File.WriteAllText(rdp, "full address:s:10.0.0.9");
        File.WriteAllText(other, "x");
        Assert.Equal(DragDropEffects.Copy, DropOn("main", rdp, "drop-import"));
        Until(() => Find("message") is not null, "导入");
        Assert.Contains(Profiles.Load(), p => p.Host == "10.0.0.9");
        DropOn("main", other);
        Until(() => Find("error") is not null, "说明不能导入");
        Assert.Contains("a.txt", TextOf(Find("error")!));

        Click("new-profile");
        Assert.Equal(DragDropEffects.None, DropOn("main", rdp)); // 正在填表单时不接收
        Assert.Empty(_errors);
    }

    [Fact]
    public void Tabs_are_reordered_by_dragging()
    {
        using FakeVncServer a = new(), b = new(), c = new();
        foreach (var (server, name) in new[] { (a, "A"), (b, "名字很长的一台电脑"), (c, "C") })
        {
            if (Find("new-tab") is not null) Click("new-tab");
            Click("new-profile");
            Click("protocol-vnc");
            Fill("host", "127.0.0.1");
            Fill("port", server.Port.ToString());
            Fill("name", name);
            Click("connect");
            Until(() => server.UpdateRequests.Count > 0, "连上");
        }
        Assert.Equal(["A", "名字很长的一台电脑", "C"], Titles());

        Drag("tab-0", Center(Find("tab-2")!).X + 30, "drag-tab");
        Assert.Equal(["名字很长的一台电脑", "C", "A"], Titles());
        Assert.Contains("selected", Find("tab-1")!.Parent!.ClassName); // 拖动不切换标签

        Drag("tab-close-0", 900); // 从关闭按钮开始拖也不会关掉
        Assert.Equal(["C", "A", "名字很长的一台电脑"], Titles());
        Drag("tab-2", 0);
        Assert.Equal(["名字很长的一台电脑", "C", "A"], Titles());

        var near = Center(Find("tab-2")!);
        Drag("tab-2", near.X + 3); // 手抖仍然算点击
        Assert.Contains("selected", Find("tab-2")!.Parent!.ClassName);
        for (int i = 0; i < 3; i++) Click("tab-close-0");
        Assert.Empty(_errors);

        List<string> Titles() => [.. Enumerable.Range(0, 3).Select(i => TextOf(Find($"tab-{i}")!))];

        void Drag(string id, float x, string? screenshot = null) => DragMouse(id, new Point(x, Center(Find(id)!).Y), screenshot);
    }

    /// <summary>按住控件中间拖到 <paramref name="to"/> 再松手。</summary>
    void DragMouse(string id, Point to, string? screenshot = null, bool release = true)
    {
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher);
        var from = Center(Find(id)!);
        Send(RawPointerEventType.Move, from, PointerButtons.None, PointerButtons.None);
        Send(RawPointerEventType.Down, from, PointerButtons.Left, PointerButtons.Left);
        for (int i = 1; i <= 20; i++) Send(RawPointerEventType.Move, new Point(from.X + (to.X - from.X) * i / 20, from.Y + (to.Y - from.Y) * i / 20), PointerButtons.None, PointerButtons.Left);
        if (screenshot is not null) Screenshot(screenshot);
        if (release) Send(RawPointerEventType.Up, to, PointerButtons.Left, PointerButtons.None);

        void Send(RawPointerEventType type, Point at, PointerButtons changed, PointerButtons held)
        {
            _window.SendPointer(new RawPointerEvent(type, PointerType.Mouse, 1, at, changed, held, KeyModifiers.None, _clock.Now));
            Frames(2);
        }
    }

    [SshdFact]
    public void Files_dragged_out_are_downloaded_when_dropped()
    {
        using var server = new LocalSshd();
        Directory.CreateDirectory(server.PathOf("docs/inner"));
        File.WriteAllText(server.PathOf("docs/inner/in.txt"), "inner");
        File.WriteAllText(server.PathOf("notes.txt"), "from server");
        List<DraggedFile> dragged = [];
        _app.Page.StartFileDrag = (files, _) => { dragged = [.. files]; return Task.FromResult(DragDropEffects.Copy); };
        OpenSsh(server);
        Click("toggle-files");
        Until(() => Find("file-notes.txt") is not null, "列出文件");

        // 真实的拖动里系统会接管鼠标，框架收不到松开
        DragMouse("file-notes.txt", new Point(100, 300), release: false);
        var file = Assert.Single(dragged);
        Assert.Equal(("notes.txt", false), (file.Name, file.IsDirectory));
        string saved = Path.Combine(_directory, "notes 2.txt"); // 名字由系统定
        var writing = file.WriteAsync(saved);
        Until(() => writing.IsCompleted, "下载");
        Assert.True(writing.Result);
        Assert.Equal("from server", File.ReadAllText(saved));
        Assert.Contains("notes 2.txt", TextOf(Find("files")!));

        // 下一次按下要算到新的那一行；拖选中的文件时一起拖
        dragged = [];
        DragMouse("file-docs", new Point(100, 300), release: false);
        Assert.Equal("docs", Assert.Single(dragged).Name);
        _app.Page.ActiveFiles!.Select(_app.Page.ActiveFiles.Matches.Find(f => f.Name == "notes.txt")!, add: true);
        Frames();
        DragMouse("file-docs", new Point(100, 300), release: false);
        Assert.Equal(["docs", "notes.txt"], dragged.Select(f => f.Name));
        string folder = Path.Combine(_directory, "docs");
        writing = dragged[0].WriteAsync(folder);
        Until(() => writing.IsCompleted, "下载文件夹");
        Assert.Equal("inner", File.ReadAllText(Path.Combine(folder, "inner", "in.txt")));

        // 失败时不抛异常，也不留下文件
        File.Delete(server.PathOf("notes.txt"));
        string missing = Path.Combine(_directory, "missing.txt");
        writing = dragged[1].WriteAsync(missing);
        Until(() => writing.IsCompleted, "失败");
        Assert.False(writing.Result);
        Assert.Empty(Directory.GetFiles(_directory, "missing*"));

        dragged = [];
        var near = Center(Find("file-docs")!);
        DragMouse("file-docs", new Point(near.X + 2, near.Y)); // 手抖仍然算点击
        Assert.Empty(dragged);
        Click("disconnect");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Cards_are_moved_between_groups_by_dragging()
    {
        Add("甲", "公司");
        Add("乙", "家");
        Add("丙", "家");
        Click("profile-star-3");

        DragMouse(Card("甲"), Center(Find("group-家")!), "drag-card");
        Assert.Equal("家", Get("甲").Group);
        Assert.Null(Find("disconnect")); // 没有当成点击去连接
        Assert.Null(Find("group-公司"));

        DragMouse(Card("乙"), Center(Find("group- 收藏")!)); // 收藏保留原来的分组
        Assert.Equal(("家", true), (Get("乙").Group, Get("乙").IsFavorite));
        DragMouse(Card("丙"), Center(Find("group-家")!)); // 拖出收藏就是取消收藏
        Assert.Equal(("家", false), (Get("丙").Group, Get("丙").IsFavorite));

        DragMouse(Card("丙"), new Point(20, 690)); // 放到别处不变
        Assert.Equal(("家", false), (Get("丙").Group, Get("丙").IsFavorite));
        Click(Card("丙").Replace("connect", "star")); // 拖完之后照常能点
        Assert.True(Get("丙").IsFavorite);
        Assert.Empty(_errors);

        string Card(string name) => $"profile-connect-{Profiles.Load().FindIndex(p => p.Name == name)}";

        void Add(string name, string group)
        {
            Click("new-profile");
            Fill("host", "10.0.0.1");
            Fill("name", name);
            Fill("group", group);
            Click("save");
        }

        ConnectionProfile Get(string name) => Profiles.Load().First(p => p.Name == name);
    }

    [Fact]
    public void Key_files_dropped_on_the_field_are_used()
    {
        string key = Path.Combine(_directory, "my_key");
        File.WriteAllText(key, "x");
        Click("new-profile");
        Click("protocol-ssh");
        Assert.NotEqual(DragDropEffects.None, DropOn("key-file", key, "drop-key"));
        Assert.Equal(key, ((InputElement)Find("key-file")!).Value);
        Assert.Equal(DragDropEffects.None, DropOn("key-file", _directory));
        Assert.Equal(key, ((InputElement)Find("key-file")!).Value);
        Assert.Empty(_errors);
    }

    [SshdFact]
    public void Terminal_text_can_be_searched_and_resized()
    {
        using var server = new LocalSshd();
        OpenSsh(server);
        _window.TypeText("printf 'nee''dle %s\\n' 1 2 3");
        _window.TypeKey(PhysicalKey.Enter);
        Until(() => Lines().Contains("needle 3"), "命令输出");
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

    [Fact]
    public void Ssh_config_is_imported_after_choosing()
    {
        string ssh = Path.Combine(_directory, "ssh"), key = Path.Combine(ssh, "work");
        Assert.Null(Find("import-ssh-config")); // 没有配置文件时不显示
        Directory.CreateDirectory(ssh);
        File.WriteAllText(key, "");
        string config = $"""
            Host gate
                HostName gate.example.com
            Host web
                HostName 10.0.0.5
                ProxyJump gate
                LocalForward 8080 127.0.0.1:80
                ForwardAgent yes
            Host db
                HostName 10.0.0.6
                Port 2222
                ProxyCommand nc %h %p
            Host *
                User dev
                IdentityFile {key}
            """;
        File.WriteAllText(Path.Combine(ssh, "config"), config);
        Click("nav-credentials");
        Click("nav-connections");
        int before = Profiles.Load().Count;

        Click("import-ssh-config");
        Until(() => Find("config-web") is not null, "列出电脑");
        Click("config-gate"); // 没勾选，但 web 要用
        Click("config-share");
        Screenshot("ssh-config");
        Click("config-import");
        Until(() => Find("message") is not null, "导入完成");
        Assert.Contains("3 个连接、1 份凭证", TextOf(Find("message")!));
        var stored = Profiles.Load();
        Assert.Equal(before + 3, stored.Count);
        ConnectionProfile gate = stored.Single(p => p.Name == "gate"), web = stored.Single(p => p.Name == "web"), db = stored.Single(p => p.Name == "db");
        Assert.Equal((gate.Id, "10.0.0.5", 22, true), (web.JumpId, web.Host, web.Port, web.ForwardAgent));
        Assert.Equal(new PortForward(PortForwardKind.Local, 8080, "127.0.0.1", 80), Assert.Single(web.Forwards));
        Assert.Equal((2222, null), (db.Port, db.JumpId));
        Assert.NotNull(web.CredentialId);
        Assert.Equal(web.CredentialId, db.CredentialId);
        Assert.Equal(web.CredentialId, gate.CredentialId); // 一起带上的跳板机登录方式相同，也合用
        Assert.Equal(config, File.ReadAllText(Path.Combine(ssh, "config")));

        // 再来一次，都已经有了
        Click("import-ssh-config");
        Until(() => Find("config-web") is not null, "再次列出");
        Click("config-import");
        Assert.Contains("至少选择一台", TextOf(Find("transfer-error")!));
        Click("config-all");
        Click("config-import");
        Assert.Equal(before + 3, Profiles.Load().Count);
        Assert.Empty(_errors);
    }

    [SshdFact]
    public void Vnc_connects_through_a_saved_ssh_connection()
    {
        using var ssh = new LocalSshd();
        using var vnc = new FakeVncServer { Width = 500, Height = 328 };
        var gate = SshProfile(ssh, "入口");
        Import([new() { Name = "桌面", Protocol = RemoteProtocol.Vnc, Host = "127.0.0.1", Port = vnc.Port, JumpId = gate.Id },
            new() { Name = "另一个网络的桌面", Protocol = RemoteProtocol.Vnc, Host = "127.0.0.1", Port = vnc.Port }, gate]);
        var stored = Profiles.Load();
        Assert.Null(stored.Single(p => p.Name == "另一个网络的桌面").JumpId); // 地址一样也是两台
        Assert.Equal(stored.Single(p => p.Name == "入口").Id, stored.Single(p => p.Name == "桌面").JumpId);

        Click($"profile-{stored.FindIndex(p => p.Name == "桌面")}");
        ClickInForm("more-options");
        ClickInForm("gateway");
        Screenshot("vnc-gateway");
        _window.TypeKey(PhysicalKey.Escape);
        Frames();
        if (Find("save") is not null) Click("save");
        Assert.Equal(stored.Single(p => p.Name == "入口").Id, Profiles.Load().Single(p => p.Name == "桌面").JumpId);

        Click($"profile-connect-{stored.FindIndex(p => p.Name == "桌面")}");
        Until(() => Find("cert-trust") is not null, "询问 SSH 指纹");
        Click("cert-trust");
        Until(() => vnc.UpdateRequests.Count > 0, "客户端请求画面");
        Click("disconnect");
        Until(() => Find("nav-connections") is not null, "返回主页");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Agent_forwarding_is_off_until_chosen()
    {
        Click("new-profile");
        Click("protocol-ssh");
        Fill("host", "server");
        ClickInForm("more-options");
        ClickInForm("forward-agent");
        Screenshot("ssh-agent-option");
        Click("save");
        var saved = Profiles.Load().Single(p => p.Host == "server");
        Assert.True(saved.ForwardAgent);
        Assert.False(new ConnectionProfile().ForwardAgent);
        // 别人给的文件不能自己打开
        var read = ConnectionFiles.Read("a.json", ConnectionFiles.ToJson(new ExportPackage { Connections = [saved] }), null);
        Assert.False(Assert.Single(read.Connections).ForwardAgent);
        Assert.Empty(_errors);
    }

    [SshdFact]
    public void Files_dropped_on_a_vnc_screen_go_through_the_linked_ssh_connection()
    {
        using var ssh = new LocalSshd();
        using var vnc = new FakeVncServer { Width = 500, Height = 328 };
        string local = Path.Combine(_directory, "a.txt"), folder = Path.Combine(_directory, "图片");
        File.WriteAllText(local, "one");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "p.txt"), "inner");
        var files = SshProfile(ssh, "文件");
        Import([files, new() { Name = "桌面", Protocol = RemoteProtocol.Vnc, Host = "127.0.0.1", Port = vnc.Port, FilesId = files.Id },
            new() { Name = "失效", Protocol = RemoteProtocol.Vnc, Host = "10.0.0.8", Port = 1, FilesId = Guid.NewGuid() }]);
        var stored = Profiles.Load();
        Assert.Equal(stored.Single(p => p.Name == "文件").Id, stored.Single(p => p.Name == "桌面").FilesId);
        Assert.Null(stored.Single(p => p.Name == "失效").FilesId); // 不会用上本机的其他连接

        Click($"profile-{stored.FindIndex(p => p.Name == "桌面")}");
        ClickInForm("more-options");
        Screenshot("vnc-files-link");
        ClickInForm("save"); // 保存之后关联还在
        Assert.Equal(stored.Single(p => p.Name == "文件").Id, Profiles.Load().Single(p => p.Name == "桌面").FilesId);

        Click($"profile-connect-{stored.FindIndex(p => p.Name == "桌面")}");
        Until(() => vnc.UpdateRequests.Count > 0, "客户端请求画面");
        Until(() => Find("toggle-files") is not null, "有文件按钮");
        Assert.Equal(DragDropEffects.Copy, DropOn("desktop", local, "drop-vnc"));
        Until(() => Find("cert-trust") is not null, "询问指纹");
        Click("cert-trust");
        Until(() => Find("file-a.txt") is not null, "打开面板并上传");
        Assert.Equal("one", File.ReadAllText(ssh.PathOf("a.txt")));
        DropOn("desktop", folder);
        Until(() => Find("file-图片") is not null, "上传文件夹");
        Until(() => File.Exists(ssh.PathOf("图片/p.txt")), "文件夹里的文件");
        Screenshot("vnc-files");
        Click("toggle-files");
        Assert.Null(Find("files"));
        Click("disconnect");
        Assert.Empty(_errors);
    }

    [Fact]
    public void Dropping_on_a_vnc_screen_without_a_link_explains_why_not()
    {
        using var vnc = new FakeVncServer { Width = 500, Height = 328 };
        string local = Path.Combine(_directory, "a.txt");
        File.WriteAllText(local, "one");
        Click("new-profile");
        Click("protocol-vnc");
        Fill("host", "127.0.0.1");
        Fill("port", vnc.Port.ToString());
        Click("connect");
        Until(() => vnc.UpdateRequests.Count > 0, "客户端请求画面");
        _ = vnc.SendUpdateAsync(FakeVncServer.Raw(0, 0, 500, 328, (_, _) => 0xFF0000u));
        Until(() => _window.Framebuffer!.GetPixel(100, 400) == Color.FromRgb(255, 0, 0), "画面显示");
        Assert.Null(Find("toggle-files"));

        using (var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher))
        {
            var data = Dropped(local);
            var center = Center(Find("desktop")!);
            _window.SendDragEnter(data, center, DragDropEffects.Copy, KeyModifiers.None);
            Assert.Equal(DragDropEffects.None, _window.SendDragOver(data, center, DragDropEffects.Copy, KeyModifiers.None));
            Frames();
            Assert.Contains("SSH", TextOf(Find("drop-note")!));
            Screenshot("drop-refused");
            _window.SendDragLeave();
            Frames();
            Assert.Empty(_errors);
            Assert.Null(Find("drop-note"));
        }

        // RDP 收到文件之后的动作：点一下放下的位置，再按 Ctrl+V
        while (vnc.Pointers.TryTake(out _)) { }
        _app.Page.ActiveScreen!.PasteAt(new Point(600, 44 + 200));
        Assert.Equal([(0, 300, 100), (1, 300, 100), (0, 300, 100)], Enumerable.Range(0, 3).Select(_ => vnc.Pointers.Take()));
        Assert.Equal([(0xFFE3u, true), (0x76u, true), (0x76u, false), (0xFFE3u, false)], Enumerable.Range(0, 4).Select(_ => vnc.Keys.Take()));
        Assert.Empty(_errors);
    }

    [Fact]
    public void Files_are_only_offered_to_rdp_when_allowed()
    {
        string local = Path.Combine(_directory, "a.txt");
        File.WriteAllText(local, "");
        var over = new DragEvent("dragover", Dropped(local), default, DragDropEffects.Copy, KeyModifiers.None);
        ConnectionProfile rdp = new() { Protocol = RemoteProtocol.Rdp, Host = "h" };
        Assert.Contains(OperatingSystem.IsLinux() ? "Linux" : "复制粘贴文件", Refused(rdp));
        Assert.Contains("只看", Refused(rdp with { ViewOnly = true, TransferFiles = true }));
        Assert.NotEmpty(Refused(rdp with { SyncClipboard = false, TransferFiles = true }));

        string Refused(ConnectionProfile profile)
        {
            string hint = new SessionTab(profile, new("", ""), null!, null!, null!).ScreenHint(over, out bool accepts)!;
            Assert.False(accepts);
            return hint;
        }
    }

    void Import(List<ConnectionProfile> connections)
    {
        var file = Storage.CreateTempFile("in.json", ConnectionFiles.ToJson(new ExportPackage { Connections = connections }));
        Storage.EnqueueOpenFiles(file);
        Click("import");
        Until(() => Find("message") is not null, "导入完成");
    }
}
