using System.Text;
using AwAUI;
using AwAUI.Platform;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>远端文件：查看、修改、上传下载，以及各处之间的拖放。</summary>
public sealed class FilesTests : UiTest
{
    const DragDropEffects CopyOrMove = DragDropEffects.Copy | DragDropEffects.Move;

    TaskCompletionSource<DragDropEffects> _dragging = new();

    /// <summary>登记好每台服务器，打开第一台的 <paramref name="way"/>。</summary>
    void OpenServers(Way way, params LocalSshd[] servers)
    {
        List<Account> accounts = [.. servers.Select((s, i) => new Account { Name = "账户" + i, Username = Environment.UserName, KeyFile = s.PathOf("ed25519") })];
        Start(new() { Accounts = accounts, Devices = [.. servers.Select((s, i) => new Device { Name = "服务器" + i, Address = "127.0.0.1", Tint = i, AccountId = accounts[i].Id, Ssh = new() { Port = s.Port } })] });
        Shell.StartFileDrag = (_, _) => _dragging.Task;
        Enter(0, way);
    }

    LiveSession Enter(int device, Way way)
    {
        LiveSession session = null!;
        Do(() => session = Shell.Open(Workspace.Library.Devices[device], way)!);
        Until(() => Find("cert-trust") is not null || session.Phase == LivePhase.Live, "连接");
        if (Find("cert-trust") is not null) Click("cert-trust");
        Until(() => session.Phase == LivePhase.Live, "登录");
        return session;
    }

    void CloseAll()
    {
        Do(() => { foreach (var session in Shell.Live.ToList()) Shell.Close(session); });
        Assert.Empty(Errors);
    }

    DataTransfer Dropped(string path) => Directory.Exists(path)
        ? new() { Uris = [new Uri(path)] }
        : new() { Files = [Platform.HeadlessStorageProvider.TryGetFileFromPathAsync(path).GetAwaiter().GetResult()!] };

    /// <summary>从列表里拖起一行，像系统那样一直拖着，直到返回值释放。</summary>
    IDisposable Lift(string id)
    {
        var dragging = _dragging = new();
        var at = Center(The(id));
        Pointer(RawPointerEventType.Move, at, PointerButtons.None, PointerButtons.None);
        Pointer(RawPointerEventType.Down, at, PointerButtons.Left, PointerButtons.Left);
        for (int i = 1; i <= 4; i++) Pointer(RawPointerEventType.Move, at - new Point(i * 10, 0), PointerButtons.None, PointerButtons.Left);
        Frames();
        Assert.NotNull(RemoteDrag.Current);
        return new Finish(() =>
        {
            Pointer(RawPointerEventType.Up, at, PointerButtons.Left, PointerButtons.None);
            dragging.SetResult(DragDropEffects.None);
            Until(() => RemoteDrag.Current is null, "拖完");
        });
    }

    sealed class Finish(Action action) : IDisposable { public void Dispose() => action(); }

    DragDropEffects Over(string id, DataTransfer data, string? shot = null, KeyModifiers modifiers = KeyModifiers.None)
    {
        var at = Center(The(id));
        var effect = DragDropEffects.None;
        Do(() =>
        {
            Window.SendDragEnter(data, at, CopyOrMove, modifiers);
            effect = Window.SendDragOver(data, at, CopyOrMove, modifiers);
        });
        if (shot is not null) Shot(shot);
        return effect;
    }

    DragDropEffects Drop(string id, DataTransfer data, KeyModifiers modifiers = KeyModifiers.None, string? shot = null)
    {
        var effect = Over(id, data, shot, modifiers);
        Do(() => Window.SendDrop(data, Center(The(id)), CopyOrMove, modifiers));
        return effect;
    }

    [SshdFact]
    public void Files_are_browsed_edited_renamed_and_deleted()
    {
        using var server = new LocalSshd();
        Directory.CreateDirectory(server.PathOf("docs"));
        File.WriteAllText(server.PathOf("note.txt"), "first\r\nsecond\r\n");
        File.WriteAllBytes(server.PathOf("data.bin"), [1, 0, 2]);
        OpenServers(Way.Files, server);
        Appears("file-note.txt");

        // 看一眼，直接改
        Menu("file-note.txt", "看一眼");
        Appears("peek-text");
        Assert.Null(Find("peek-save"));
        Shot("peek");
        Fill("peek-text", "changed");
        Key(PhysicalKey.Enter);
        Type("again");
        Click("peek-save");
        Until(() => File.ReadAllText(server.PathOf("note.txt")) == "changed\r\nagain", "保存，换行照旧");
        Vanishes("peek-save");
        Assert.Equal("已保存", TextOf("peek-note"));
        Click("peek-close");
        Assert.Null(Find("peek"));
        Menu("file-data.bin", "看一眼");
        Until(() => TextOf("peek-message").Contains("不是文字"), "不认识的文件");
        Click("peek-close");

        // 新建、改名、删除
        Click("files-new-folder");
        Fill("name-text", "新的");
        Key(PhysicalKey.Enter);
        Appears("file-新的");
        Click("file-note.txt");
        Click("files-rename");
        Fill("name-text", "renamed.txt");
        Key(PhysicalKey.Enter);
        Appears("file-renamed.txt");
        Assert.True(File.Exists(server.PathOf("renamed.txt")));
        Click("files-filter");
        Type("ren");
        Until(() => Find("file-docs") is null, "筛选");
        Click("file-renamed.txt");
        Click("files-delete");
        Shot("files-delete");
        Click("confirm-ok");
        Until(() => !File.Exists(server.PathOf("renamed.txt")), "删除");
        Fill("files-filter", "");

        // 进出文件夹，直接输入位置
        Menu("file-docs", "打开");
        Until(() => Shell.Live[0].Files!.Path.EndsWith("/docs"), "进入文件夹");
        Click("files-up");
        Appears("file-docs");
        Click("files-type-path");
        Fill("files-path", server.PathOf("docs"));
        Key(PhysicalKey.Enter);
        Until(() => Shell.Live[0].Files!.Path.EndsWith("/docs"), "按输入的位置打开");
        CloseAll();
    }

    [SshdFact]
    public void Dropped_files_are_uploaded_and_conflicts_are_asked()
    {
        using var server = new LocalSshd();
        string local = Path.Combine(Folder, "a.txt"), folder = Path.Combine(Folder, "pack");
        File.WriteAllText(local, "one");
        Directory.CreateDirectory(Path.Combine(folder, "deep"));
        File.WriteAllText(Path.Combine(folder, "deep", "x.txt"), "x");
        OpenServers(Way.Files, server);
        Assert.Equal(DragDropEffects.Copy, Drop("files-list", Dropped(local), shot: "drop-files"));
        Until(() => File.Exists(server.PathOf("a.txt")) && File.ReadAllText(server.PathOf("a.txt")) == "one", "上传");
        Appears("transfers-clear");
        Shot("transfers");
        Drop("files-list", Dropped(folder));
        Until(() => File.Exists(server.PathOf("pack/deep/x.txt")), "上传文件夹");
        File.WriteAllText(local, "two");
        Drop("files-list", Dropped(local));
        Appears("files-overwrite-ok");
        Click("files-overwrite-ok");
        Until(() => File.ReadAllText(server.PathOf("a.txt")) == "two", "覆盖");

        Do(() => Shell.Live[0].Files!.Download(Shell.Live[0].Files!.Matches.Where(f => f.Name == "pack").ToList(), Path.Combine(Folder, "ssh")));
        Until(() => File.Exists(Path.Combine(Folder, "ssh", "pack", "deep", "x.txt")), "下载文件夹");
        CloseAll();
    }

    [SshdFact]
    public void Files_are_moved_into_folders_and_back()
    {
        using var server = new LocalSshd();
        Directory.CreateDirectory(server.PathOf("docs/inner"));
        File.WriteAllText(server.PathOf("abc.txt"), "from server");
        OpenServers(Way.Files, server);
        Appears("file-abc.txt");
        using (Lift("file-abc.txt"))
        {
            Assert.Equal(DragDropEffects.None, Over("file-abc.txt", new())); // 就在这个文件夹里
            Assert.Null(Find("files-hint"));
            Assert.Equal(DragDropEffects.Move, Drop("file-docs", new(), shot: "drag-move"));
        }
        Until(() => File.Exists(server.PathOf("docs/abc.txt")) && Find("files-moved") is not null, "移动");
        Assert.False(File.Exists(server.PathOf("abc.txt")));
        Click("files-undo");
        Until(() => File.Exists(server.PathOf("abc.txt")) && Find("file-abc.txt") is not null, "撤销");

        // 同名：移动不提供覆盖，可以两个都保留；按住复制键是复制
        File.WriteAllText(server.PathOf("docs/abc.txt"), "old");
        using (Lift("file-abc.txt")) Assert.Equal(DragDropEffects.Copy, Drop("file-docs", new(), OperatingSystem.IsMacOS() ? KeyModifiers.Alt : KeyModifiers.Control));
        Appears("files-keep-both");
        Shot("files-conflict");
        Click("files-keep-both");
        Until(() => File.Exists(server.PathOf("docs/abc (2).txt")) && File.ReadAllText(server.PathOf("docs/abc (2).txt")) == "from server", "两个都保留");
        using (Lift("file-abc.txt")) Drop("file-docs", new());
        Appears("files-overwrite");
        Assert.Null(Find("files-overwrite-ok"));
        Click("files-overwrite-cancel");
        Assert.Equal("old", File.ReadAllText(server.PathOf("docs/abc.txt")));

        // 文件夹不能放进自己；停一会儿打开文件夹，再放到“上一级”
        using (Lift("file-docs")) Assert.Equal(DragDropEffects.None, Over("file-docs", new()));
        using (Lift("file-abc.txt"))
        {
            Over("file-docs", new());
            Appears("file-inner");
            Do(Window.SendDragLeave);
        }
        string parent = "crumb-" + Path.GetFileName(Path.GetDirectoryName(Shell.Live[0].Files!.Path));
        using (Lift("file-inner")) Assert.Equal(DragDropEffects.Move, Drop(parent, new()));
        Until(() => Directory.Exists(server.PathOf("inner")), "放到路径里的上一级");
        CloseAll();
    }

    [SshdFact]
    public void Files_are_copied_to_another_server_through_its_thumbnail()
    {
        using LocalSshd first = new(), second = new();
        Directory.CreateDirectory(second.PathOf("folder/sub"));
        File.WriteAllText(second.PathOf("folder/sub/x.txt"), "deep");
        OpenServers(Way.Files, first, second);
        Enter(1, Way.Files);
        Appears("file-folder");
        using (Lift("file-folder"))
        {
            Assert.Equal(DragDropEffects.None, Over("thumb-1", new())); // 自己
            Assert.Equal(DragDropEffects.Copy, Over("thumb-0", new(), "drag-to-thumb"));
            Until(() => Shell.Shown == Shell.Live[0], "停住后切换过去");
            Assert.Equal(DragDropEffects.Copy, Drop("thumb-0", new()));
        }
        Until(() => File.Exists(first.PathOf("folder/sub/x.txt")) && File.ReadAllText(first.PathOf("folder/sub/x.txt")) == "deep", "复制到另一台");
        Assert.True(File.Exists(second.PathOf("folder/sub/x.txt")));
        CloseAll();
    }

    [SshdFact]
    public void Dropping_on_the_command_line_pastes_or_uploads_to_its_folder()
    {
        using var server = new LocalSshd();
        Directory.CreateDirectory(server.PathOf("work dir"));
        File.WriteAllText(server.PathOf("it's.txt"), "");
        string local = Path.Combine(Folder, "a.txt");
        File.WriteAllText(local, "one");
        OpenServers(Way.Shell, server);
        var shell = Shell.Live[0];
        Until(() => ScreenOf(shell).Contains("ready>"), "提示符");
        Type("cd 'work dir'");
        Key(PhysicalKey.Enter);
        Until(() => ScreenOf(shell).Split("ready>").Length > 2, "换文件夹");
        Assert.Equal(DragDropEffects.Copy, Over("terminal", Dropped(local)));
        Until(() => TextOf("drop-hint-text").Contains("work dir"), "问到当前文件夹");
        Shot("drop-terminal");
        Drop("terminal", Dropped(local));
        Until(() => File.Exists(server.PathOf("work dir/a.txt")), "上传到命令行所在的文件夹");

        // 文字：一行直接粘贴，多行先问
        Drop("terminal", new() { Text = "echo one\x1b" });
        Until(() => ScreenOf(shell).Contains("echo one"), "粘贴");
        Do(shell.FocusRemote);
        Key(PhysicalKey.KeyU, KeyModifiers.Control);
        Drop("terminal", new() { Text = "echo two\r\necho three\n" });
        Appears("paste-ok");
        Click("paste-cancel");
        Assert.DoesNotContain("echo two", ScreenOf(shell));

        // 旁边的文件拖进来：填入路径
        Do(() => Shell.OpenFilesBeside(shell));
        Appears("file-it's.txt");
        using (Lift("file-it's.txt")) Drop("terminal", new());
        Until(() => ScreenOf(shell).Contains("it'\\''s.txt'"), "填入路径");
        CloseAll();
    }
}
