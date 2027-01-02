using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using RemoteOne.Core.Ssh;
using RemoteOne.Ui;

namespace RemoteOne;

/// <summary>一台设备上的文件，显示一个 <see cref="FileBrowser"/>。可以放在桌面或命令行旁边，互相拖。</summary>
public sealed partial class FilesPane
{
    public Shell Shell { get; set; } = null!;
    public LiveSession Session { get; set; } = null!;
    public FileBrowser Browser { get; set; } = null!;

    readonly State<string> _address = new("");
    readonly State<bool> _typing = new(false);
    readonly State<RemoteFile?> _peeked = new(null);
    readonly State<string?> _dropTarget = new(null), _dropHint = new(null); // 会放进哪个文件夹
    readonly State<List<RemoteFile>?> _fetch = new(null); // 拖出去没有成功的，可以先取回本机
    readonly HoverTimer _hover;
    readonly EdgeScroller _scroller;

    public FilesPane() => (_hover, _scroller) = (new(Dispatcher), new(Dispatcher));

    AwAUI.Threading.IDispatcher? Dispatcher() => Root?.Host?.Dispatcher;

    StorageProvider Files => Root!.Host!.Platform.Files;

    protected override void OnUnmount() => EndDrag();

    // ---------------------------------------------------------------- 在哪里

    /// <summary>从根目录到当前文件夹的每一级；太深时只留最后几级。</summary>
    List<(string Name, string Path)> Crumbs
    {
        get
        {
            const int MaxShown = 5;
            List<(string, string)> all = [];
            for (string path = Browser.Path; ; path = SshFiles.Parent(path))
            {
                all.Insert(0, (path == "/" ? "/" : FileBrowser.NameOf(path), path));
                if (path == "/" || path == SshFiles.Parent(path)) break;
            }
            return all.Count > MaxShown ? all[^MaxShown..] : all;
        }
    }

    void StartTyping() => (_address.Value, _typing.Value) = (Browser.Path, true);

    void GoTyped()
    {
        _typing.Value = false;
        Browser.Go(_address.Value);
    }

    void Click(RemoteFile file, KeyModifiers modifiers) => Browser.Select(file, (modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0);

    void Open(RemoteFile file)
    {
        if (!file.IsDirectory && file.IsRegular) _peeked.Value = file;
        else Browser.OpenItem(file);
    }

    void OnKey(KeyEvent e)
    {
        if (e.Target is Element { Id: "files-path" or "files-filter" }) return;
        switch (e.Key)
        {
            case "Backspace": Browser.Up(); break;
            case "Enter" when Browser.Selection is [var one]: Open(one); break;
            case "Delete" when Browser.Selection is { Count: > 0 } chosen: AskDelete(chosen); break;
            case "F2" when Browser.Selection is [var one]: Rename(one); break;
            default: return;
        }
        e.PreventDefault();
    }

    // ---------------------------------------------------------------- 操作

    Node UploadButton => new AwAUI.UI.Button { Id = "files-upload", Class = "pill strong", Children = [new Icon { Document = ArcIcons.Upload, Size = "15px" }, new Text("上传")] };

    List<ArcMenuItem> UploadMenu =>
    [
        new("upload-files", "选文件…", Icon: ArcIcons.File, OnClick: PickFiles),
        new("upload-folder", "选文件夹…", Icon: ArcIcons.Folder, OnClick: PickFolder),
    ];

    List<ArcMenuItem> MenuOf(RemoteFile file) =>
    [
        new("open-file", file.IsDirectory ? "打开" : "看一眼", Icon: file.IsDirectory ? ArcIcons.FolderOpen : ArcIcons.Eye, OnClick: () => Open(file)),
        new("download-file", "下载…", Icon: ArcIcons.Download, OnClick: () => { Choose(file); Download(); }),
        new("copy-path", "复制路径", Icon: ArcIcons.Copy, OnClick: () => _ = Root?.Host?.Window.Clipboard?.SetTextAsync(file.Path)),
        ArcMenuItem.Separator("line"),
        new("rename-file", "改名", Icon: ArcIcons.Pencil, OnClick: () => Rename(file)),
        new("delete-file", "删除", Icon: ArcIcons.Trash2, Danger: true, OnClick: () => { Choose(file); AskDelete(Browser.Selection); }),
    ];

    /// <summary>右键点的不在选中的里面时，改成只选它。</summary>
    void Choose(RemoteFile file)
    {
        if (!Browser.IsSelected(file)) Browser.Select(file, add: false);
    }

    void NewFolder()
    {
        var browser = Browser;
        Shell.Ask(shell => new NameCard { Shell = shell, Title = "新文件夹的名字", Done = name => _ = browser.CreateDirectory(name) });
    }

    void Rename(RemoteFile file)
    {
        var browser = Browser;
        Shell.Ask(shell => new NameCard { Shell = shell, Title = "新名字", Value = file.Name, Done = name => { if (name != file.Name) _ = browser.Rename(file, name); } });
    }

    void AskDelete(List<RemoteFile> targets)
    {
        var browser = Browser;
        string detail = (targets.Exists(f => f.IsDirectory && !f.IsLink) ? "文件夹里的内容会一起删除，" : "") + "删除后无法恢复。";
        Shell.Ask(shell => new ConfirmCard { Shell = shell, Title = targets.Count == 1 ? $"删除“{targets[0].Name}”？" : $"删除选中的 {targets.Count} 项？", Detail = detail, Action = "删除", Confirmed = () => _ = browser.Delete(targets) });
    }

    async void PickFiles()
    {
        try { Upload((await Files.OpenFilesAsync(new() { Title = "上传文件", AllowMultiple = true })).Select(f => f.Path)); }
        catch (Exception) { } // async void：选择文件的窗口出错时当作取消
    }

    async void PickFolder()
    {
        try { Upload([(await Files.OpenFolderAsync(new() { Title = "上传文件夹" }))?.Path]); }
        catch (Exception) { }
    }

    async void Download()
    {
        var targets = Browser.Selection;
        try
        {
            if (await Files.OpenFolderAsync(new() { Title = "保存到哪个文件夹" }) is { Path: { Length: > 0 } directory }) Browser.Download(targets, directory);
        }
        catch (Exception) { }
    }

    void Upload(IEnumerable<string?> paths) => Browser.Upload([.. paths.OfType<string>()]);

    // ---------------------------------------------------------------- 拖进来

    void DragOver(DragEvent e) => DragOver(e, null);

    /// <param name="folder">拖到了这个文件夹（列表里的，或上面路径里的）上；null 表示当前文件夹。</param>
    void DragOver(DragEvent e, string? folder)
    {
        e.StopPropagation();
        if (!Browser.IsReady) return;
        string target = folder ?? Browser.Path;
        e.Effect = Browser.EffectOf(e, target);
        bool accepts = e.Effect != DragDropEffects.None;
        _dropTarget.Value = accepts ? target : null;
        _dropHint.Value = accepts ? $"把{Dragged.Describe(e.Data)}{ActionOf(e)} {FolderName(target)}" : null;
        bool holding = Dragged.HasFiles(e.Data);
        // 拖着的文件夹自己不打开
        bool opens = holding && folder is not null && !(RemoteDrag.Current is { } drag && drag.Browser == Browser && drag.Files.Exists(f => f.Path == folder));
        _hover.Over(opens ? folder : null, () => { EndDrag(); Browser.Go(folder!); });
        _scroller.Over(holding ? _list.Current : null, e.Position);
    }

    string ActionOf(DragEvent e) =>
        RemoteDrag.Current is not { } drag ? "上传到" : drag.Browser == Browser && e.Effect == DragDropEffects.Move ? "移动到" : "复制到";

    static string FolderName(string path) => path == "/" ? "/" : FileBrowser.NameOf(path);

    void EndDrag()
    {
        (_dropTarget.Value, _dropHint.Value) = (null, null);
        _hover.Cancel();
        _scroller.Stop();
    }

    /// <summary>从一行移到另一行时也会收到“离开”，紧接着的“进入”会重新设置。</summary>
    void DragLeave(DragEvent e) => (_dropTarget.Value, _dropHint.Value) = (null, null);

    void LeavePanel(DragEvent e)
    {
        if (_root.Current?.GetBoundingClientRect().Contains(e.Position) == true) DragLeave(e);
        else EndDrag();
    }

    void Drop(DragEvent e, string? folder)
    {
        e.StopPropagation();
        EndDrag();
        if (!Browser.IsReady) return;
        string target = folder ?? Browser.Path;
        e.Effect = Browser.EffectOf(e, target);
        if (e.Effect == DragDropEffects.None) return;
        Browser.Drop(e, target);
    }

    // ---------------------------------------------------------------- 拖出去

    readonly Ref<Element> _root = new(), _list = new();
    RemoteFile? _grabbed;
    FileTransfer? _grabbedTransfer;
    Point _grabbedAt;

    void Grab(PointerEvent e, RemoteFile file)
    {
        if (e.Button == PointerButtons.Left) (_grabbed, _grabbedTransfer, _grabbedAt) = (file, null, e.Position);
    }

    /// <summary>已经下载到本机的，可以从传输列表里直接拖走。</summary>
    void Grab(PointerEvent e, FileTransfer transfer)
    {
        if (e.Button == PointerButtons.Left && transfer is { IsFinished: true, IsFailed: false, LocalPath: { } path } && (File.Exists(path) || Directory.Exists(path)))
            (_grabbed, _grabbedTransfer, _grabbedAt) = (null, transfer, e.Position);
    }

    void Release() => (_grabbed, _grabbedTransfer) = (null, null);

    /// <summary>拖的是选中的文件之一时，选中的一起拖；否则只拖这一个。</summary>
    void DragOut(PointerEvent e)
    {
        var (file, transfer) = (_grabbed, _grabbedTransfer);
        if (file is null && transfer is null) return;
        if ((e.Buttons & PointerButtons.Left) == 0) { Release(); return; }
        if (Math.Abs(e.Position.X - _grabbedAt.X) + Math.Abs(e.Position.Y - _grabbedAt.Y) < Shell.DragThreshold) return;
        Release();
        // 之后的鼠标事件归系统，框架收不到松开。不释放的话，下一次点击会算到这一行上
        for (var element = e.Target as Element; element is not null; element = element.Parent)
            if (element.HasPointerCapture(e.PointerId)) element.ReleasePointerCapture(e.PointerId);
        if (_root.Current is not { } root) return;
        if (transfer is not null) DragLocal(root, transfer.LocalPath!);
        else
        {
            if (!Browser.IsSelected(file!)) Browser.Select(file!, add: false);
            DragRemote(root, Browser.Selection);
        }
    }

    static async void DragLocal(Element from, string path)
    {
        try { await from.StartDragAsync(new() { Files = [new LocalItem(path)] }); }
        catch (Exception) { } // async void：没有拖起来，再拖一次就是
    }

    async void DragRemote(Element from, List<RemoteFile> files)
    {
        var drag = RemoteDrag.Current = new(Browser, files);
        _fetch.Value = null;
        try
        {
            if (Shell.StartFileDrag is { } start) await start(Browser.ForDragging(files), from);
            else if (await from.StartDragAsync(new() { Custom = { ["application/x-remoteone-files"] = [1] } }, DragDropEffects.Copy | DragDropEffects.Move) == DragDropEffects.None)
                _fetch.Value = files;
        }
        catch (Exception) { }
        finally { if (RemoteDrag.Current == drag) RemoteDrag.Current = null; }
    }

    async void Fetch()
    {
        var files = _fetch.Value;
        _fetch.Value = null;
        if (files is not null) await Browser.DownloadTemporary(files);
    }

    string RowClass(RemoteFile file) => "file" + (Browser.IsSelected(file) ? " selected" : "") + (_dropTarget.Value == file.Path ? " target" : "");

    static SvgDocument IconOf(RemoteFile file) => file.IsDirectory ? ArcIcons.Folder : Path.GetExtension(file.Name).ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" => ArcIcons.FileImage,
        ".zip" or ".gz" or ".tar" or ".xz" or ".7z" or ".rar" or ".tgz" or ".zst" => ArcIcons.FileArchive,
        ".sh" or ".py" or ".js" or ".ts" or ".cs" or ".c" or ".cpp" or ".go" or ".rs" or ".json" or ".yml" or ".yaml" or ".toml" or ".xml" or ".html" or ".css" => ArcIcons.FileCode,
        ".txt" or ".md" or ".log" or ".conf" or ".ini" or ".pdf" or ".doc" or ".docx" => ArcIcons.FileText,
        ".mp4" or ".mov" or ".mkv" or ".mp3" or ".flac" or ".wav" => ArcIcons.FilePlay,
        _ => ArcIcons.File,
    };

    static string Detail(FileTransfer t) =>
        t.IsFinished || t.Result.Length > 0 ? t.Result
        : t.Total > 0 ? $"{FileBrowser.SizeText(t.Done)} / {FileBrowser.SizeText(t.Total)}" : FileBrowser.SizeText(t.Done);
}
