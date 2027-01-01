using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>窗口里面的拖放：文件面板、标签、命令行、分屏和卡片。</summary>
public sealed partial class ShellTests
{
    const DragDropEffects CopyOrMove = DragDropEffects.Copy | DragDropEffects.Move;

    TaskCompletionSource<DragDropEffects> _dragging = new();

    /// <summary>从文件面板拖起一行，像系统那样一直拖着，直到返回值释放。</summary>
    IDisposable Lift(string id)
    {
        var dragging = _dragging = new();
        DragMouse(id, new Point(Center(Find(id)!).X - 40, Center(Find(id)!).Y), release: false);
        if (RemoteDrag.Current is null) Screenshot("lift-failed");
        Assert.NotNull(RemoteDrag.Current);
        return new Finish(() =>
        {
            dragging.SetResult(DragDropEffects.None);
            Until(() => RemoteDrag.Current is null, "拖完");
        });
    }

    sealed class Finish(Action action) : IDisposable { public void Dispose() => action(); }

    DragDropEffects Over(string id, DataTransfer data, string? screenshot = null, KeyModifiers modifiers = KeyModifiers.None)
    {
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher);
        var at = Center(Find(id)!);
        _window.SendDragEnter(data, at, CopyOrMove, modifiers);
        var effect = _window.SendDragOver(data, at, CopyOrMove, modifiers);
        Frames();
        if (screenshot is not null) Screenshot(screenshot);
        return effect;
    }

    DragDropEffects DropData(string id, DataTransfer data, KeyModifiers modifiers = KeyModifiers.None, string? screenshot = null)
    {
        var effect = Over(id, data, screenshot, modifiers);
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher);
        _window.SendDrop(data, Center(Find(id)!), CopyOrMove, modifiers);
        Frames();
        return effect;
    }

    [SshdFact]
    public void Files_are_moved_into_folders_and_back_by_dragging()
    {
        using var server = new LocalSshd();
        Directory.CreateDirectory(server.PathOf("docs/inner"));
        File.WriteAllText(server.PathOf("abc.txt"), "from server");
        _app.Page.StartFileDrag = (_, _) => _dragging.Task;
        OpenSsh(server);
        Click("toggle-files");
        Until(() => Find("file-abc.txt") is not null, "列出文件");

        using (Lift("file-abc.txt"))
        {
            Assert.Equal(DragDropEffects.None, Over("file-abc.txt", new())); // 就在这个文件夹里
            Assert.Null(Find("files-hint"));
            Assert.Equal(DragDropEffects.Move, DropData("file-docs", new(), screenshot: "drag-move"));
        }
        Until(() => File.Exists(server.PathOf("docs/abc.txt")) && Find("files-moved") is not null, "移动");
        Assert.False(File.Exists(server.PathOf("abc.txt")));
        Screenshot("files-moved");
        Click("files-undo");
        Until(() => File.Exists(server.PathOf("abc.txt")) && Find("file-abc.txt") is not null, "撤销");
        Assert.Null(Find("files-moved"));

        // 同名：移动不提供覆盖，可以两个都保留；按住复制键是复制
        File.WriteAllText(server.PathOf("docs/abc.txt"), "old");
        using (Lift("file-abc.txt")) Assert.Equal(DragDropEffects.Copy, DropData("file-docs", new(), OperatingSystem.IsMacOS() ? KeyModifiers.Alt : KeyModifiers.Control));
        Until(() => Find("files-keep-both") is not null, "询问同名");
        Screenshot("files-conflict");
        Click("files-keep-both");
        Until(() => File.Exists(server.PathOf("docs/abc (2).txt")), "两个都保留");
        Until(() => File.ReadAllText(server.PathOf("docs/abc (2).txt")) == "from server", "复制完");
        Assert.True(File.Exists(server.PathOf("abc.txt")));
        using (Lift("file-abc.txt")) DropData("file-docs", new());
        Until(() => Find("files-overwrite") is not null, "询问同名");
        Assert.Null(Find("files-overwrite-ok"));
        Click("files-overwrite-cancel");
        Assert.Equal("old", File.ReadAllText(server.PathOf("docs/abc.txt")));

        // 文件夹不能放进自己；停一会儿打开文件夹，再放到“上一级”
        using (Lift("file-docs")) Assert.Equal(DragDropEffects.None, Over("file-docs", new()));
        using (Lift("file-abc.txt"))
        {
            Over("file-docs", new());
            Until(() => Find("file-inner") is not null, "停住后打开文件夹");
            _window.SendDragLeave();
        }
        using (Lift("file-inner")) Assert.Equal(DragDropEffects.Move, DropData("files-up", new()));
        Until(() => Directory.Exists(server.PathOf("inner")), "放到上一级");
        Assert.False(Directory.Exists(server.PathOf("docs/inner")));
        Click("disconnect");
        Assert.Empty(_errors);
    }

    [SshdFact]
    public void Files_are_copied_between_servers_through_the_tab()
    {
        using var first = new LocalSshd();
        using var second = new LocalSshd();
        Directory.CreateDirectory(second.PathOf("folder/sub"));
        File.WriteAllText(second.PathOf("folder/sub/x.txt"), "deep");
        _app.Page.StartFileDrag = (_, _) => _dragging.Task;
        OpenSsh(first);
        Click("home");
        OpenSsh(second);
        Click("toggle-files");
        Until(() => Find("file-folder") is not null, "列出文件");
        using (Lift("file-folder"))
        {
            Assert.Equal(DragDropEffects.None, Over("tab-1", new())); // 自己的标签
            Assert.Equal(DragDropEffects.Copy, Over("tab-0", new(), "drag-to-tab"));
            Until(() => Find("tab-0")!.Parent!.ClassName!.Contains("selected"), "停住后切换标签");
            Assert.Equal(DragDropEffects.Copy, DropData("tab-0", new()));
        }
        Until(() => File.Exists(first.PathOf("folder/sub/x.txt")) && File.ReadAllText(first.PathOf("folder/sub/x.txt")) == "deep", "复制到另一台");
        Until(() => Find("file-folder") is not null, "面板已打开");
        Assert.True(File.Exists(second.PathOf("folder/sub/x.txt")));
        Click("disconnect");
        Click("disconnect");
        Assert.Empty(_errors);
    }

    [SshdFact]
    public void Dropping_on_the_command_line_pastes_or_uploads_to_its_folder()
    {
        using var server = new LocalSshd();
        Directory.CreateDirectory(server.PathOf("work dir"));
        File.WriteAllText(server.PathOf("it's.txt"), "");
        string local = Path.Combine(_directory, "a.txt");
        File.WriteAllText(local, "one");
        _app.Page.StartFileDrag = (_, _) => _dragging.Task;
        OpenSsh(server);
        _window.TypeText("cd 'work dir'");
        _window.TypeKey(PhysicalKey.Enter);
        Until(() => Lines().Split("ready>").Length > 2, "换文件夹");
        Assert.Equal(DragDropEffects.Copy, Over("terminal", Dropped(local)));
        Until(() => TextOf(Find("drop-hint")!).Contains("work dir"), "问到当前文件夹");
        Screenshot("drop-terminal-cwd");
        DropData("terminal", Dropped(local));
        Until(() => File.Exists(server.PathOf("work dir/a.txt")), "上传到命令行所在的文件夹");
        Until(() => Find("files-path") is not null, "面板已打开");

        // 自己的文件：填入路径
        Click("files-up");
        Until(() => Find("file-it's.txt") is not null, "上一级");
        using (Lift("file-it's.txt")) DropData("terminal", new());
        Until(() => Lines().Contains("it'\\''s.txt'"), "填入路径：" + Lines());
        _window.TypeKey(PhysicalKey.KeyU, KeyModifiers.Control);

        // 文字：一行直接粘贴，多行先问
        DropData("terminal", new() { Text = "echo one\x1b" });
        Until(() => Lines().Contains("echo one"), "粘贴");
        _window.TypeKey(PhysicalKey.KeyU, KeyModifiers.Control);
        DropData("terminal", new() { Text = "echo two\r\necho three\n" });
        Until(() => Find("paste-ok") is not null, "先确认");
        Screenshot("paste-confirm");
        Click("paste-cancel");
        Assert.DoesNotContain("echo two", Lines());
        DropData("terminal", new() { Text = "echo two\r\necho three\n" });
        Click("paste-ok");
        Until(() => Lines().Contains("echo three"), "粘贴多行");
        Assert.Null(Find("paste-ok"));
        Click("disconnect");
        Assert.Empty(_errors);
    }

    void OpenVnc(FakeVncServer server, string name)
    {
        Click("new-profile");
        Segment("VNC");
        Fill("host", "127.0.0.1");
        Fill("port", server.Port.ToString());
        Fill("name", name);
        Click("connect");
        Until(() => server.UpdateRequests.Count > 0, "连上");
    }

    List<Element> Panes() => [.. Find("panes")!.Children.Where(c => c.Id?.StartsWith("pane-tab-item-") == true)];

    [Fact]
    public void Tabs_are_dragged_into_split_panes()
    {
        using var first = new FakeVncServer();
        using var second = new FakeVncServer();
        OpenVnc(first, "左边");
        Click("home");
        OpenVnc(second, "右边");

        var area = Find("panes")!.GetBoundingClientRect();
        DragMouse("tab-1", new Point(area.X + 60, area.Y + area.Height / 2), "drag-split", release: false); // 拖正在看的标签，和旁边的并排
        Assert.NotNull(Find("split-preview"));
        using (AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher)) _window.TypeKey(PhysicalKey.Escape); // 放弃
        Frames();
        Assert.Null(Find("split-preview"));
        Assert.Single(Panes());
        Release(new Point(area.X + 60, area.Y + area.Height / 2));
        Assert.Single(Panes());

        DragMouse("tab-0", new Point(area.X + 60, area.Y + area.Height / 2));
        Assert.Equal(2, Panes().Count);
        Screenshot("split");
        Assert.Contains("selected", Find("tab-0")!.Parent!.ClassName);
        Assert.Contains("shown", Find("tab-1")!.Parent!.ClassName);
        Assert.Equal(area.Width / 2, Panes()[0].GetBoundingClientRect().Width, 1f);

        // 键盘跟着点到的那一格走
        while (first.Keys.TryTake(out _)) { }
        _window.TypeKey(PhysicalKey.KeyA);
        Assert.True(first.Keys.TryTake(out _, 2000));
        Click("tab-1");
        Assert.Equal(2, Panes().Count);
        _window.TypeKey(PhysicalKey.KeyB);
        Assert.True(second.Keys.TryTake(out var key, 2000));
        Assert.Equal(0x62u, key.Item1);
        ClickAt(new Point(area.X + area.Width / 4, area.Y + area.Height / 2));
        Assert.Contains("selected", Find("tab-0")!.Parent!.ClassName);

        // 拖分隔线
        using (AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher))
        {
            var from = new Point(area.X + area.Width / 2, area.Y + area.Height / 2);
            Pointer(RawPointerEventType.Down, from, PointerButtons.Left);
            Pointer(RawPointerEventType.Move, new Point(area.X + area.Width / 4, from.Y), PointerButtons.Left);
            Pointer(RawPointerEventType.Up, new Point(area.X + area.Width / 4, from.Y), PointerButtons.None);
        }
        Assert.Equal(area.Width / 4, Panes()[0].GetBoundingClientRect().Width, 2f);

        // 关掉一个，另一个占满
        Click("disconnect");
        Assert.Equal(area.Width, Assert.Single(Panes()).GetBoundingClientRect().Width);
        Click("disconnect");
        Assert.Empty(_errors);
    }

    void Pointer(RawPointerEventType type, Point at, PointerButtons held)
    {
        _window.SendPointer(new RawPointerEvent(type, PointerType.Mouse, 1, at, type == RawPointerEventType.Move ? PointerButtons.None : PointerButtons.Left, held, KeyModifiers.None, _clock.Now));
        Frames(2);
    }

    void Release(Point at)
    {
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher);
        Pointer(RawPointerEventType.Up, at, PointerButtons.None);
    }

    [Fact]
    public void Escape_restores_the_tab_order()
    {
        using var first = new FakeVncServer();
        using var second = new FakeVncServer();
        OpenVnc(first, "甲");
        Click("home");
        OpenVnc(second, "乙");
        var to = new Point(Center(Find("tab-1")!).X + 30, Center(Find("tab-1")!).Y);
        DragMouse("tab-0", to, release: false);
        Assert.Equal("乙", TextOf(Find("tab-0")!));
        using (AwAUI.Threading.DispatcherSynchronizationContext.Install(_platform.Dispatcher)) _window.TypeKey(PhysicalKey.Escape);
        Frames();
        Release(to);
        Assert.Equal("甲", TextOf(Find("tab-0")!));
        Assert.Contains("selected", Find("tab-1")!.Parent!.ClassName);
        Assert.Empty(_errors);
    }

    [Fact]
    public void Cards_are_sorted_and_grouped_together()
    {
        Import([.. new[] { "甲", "乙", "丙", "丁" }.Select(n => new ConnectionProfile { Name = n, Host = $"10.0.0.{(int)n[0]}", Port = 5900, Protocol = RemoteProtocol.Vnc })]);
        var target = Find(CardOf("甲"))!.GetBoundingClientRect();
        DragMouse(CardOf("丙"), new Point(target.X + 8, target.Y + 20), "drag-sort");
        Assert.Equal(["办公室电脑", "丙", "甲", "乙", "丁"], Names());

        // 按着多选键点两张，拖其中一张就一起走
        Choose("甲");
        Choose("丁");
        Assert.Contains("2", TextOf(Find("chosen-count")!));
        DragMouse(CardOf("甲"), new Point(500, 700 - 40), "drag-new-group", release: false);
        DragMouse(CardOf("甲"), Center(Find("new-group-zone")!));
        Fill("new-group-name", "机房");
        Screenshot("new-group");
        Click("new-group-ok");
        Assert.Equal(["甲", "丁"], Profiles.Load().Where(p => p.Group == "机房").Select(p => p.Name));
        Assert.Null(Find("chosen-count"));
        Assert.NotNull(Find("group-机房"));
        Assert.Empty(_errors);

        List<string> Names() => [.. Profiles.Load().Select(p => p.Name)];
        string CardOf(string name) => "card-" + Profiles.Load().Single(p => p.Name == name).Id;

        void Choose(string name)
        {
            var at = Center(Find(CardOf(name))!);
            foreach (var (type, held) in new[] { (RawPointerEventType.Move, PointerButtons.None), (RawPointerEventType.Down, PointerButtons.Left), (RawPointerEventType.Up, PointerButtons.None) })
                _window.SendPointer(new RawPointerEvent(type, PointerType.Mouse, 1, at, type == RawPointerEventType.Move ? PointerButtons.None : PointerButtons.Left, held, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control, _clock.Now));
            Frames();
        }
    }
}
