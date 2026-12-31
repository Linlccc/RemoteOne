using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>命令行旁边的文件面板，显示一个 <see cref="FileBrowser"/>。</summary>
public sealed partial class FilePanel
{
    enum Naming { None, Folder, Rename }

    public FileBrowser Browser { get; set; } = null!;
    public Action? OnClose { get; set; }

    /// <summary>开始拖动，拖完时完成；null 表示这个系统上只能在自己的窗口之间拖。</summary>
    public Func<IReadOnlyList<DraggedFile>, Element, Task<DragDropEffects>>? StartDrag { get; set; }

    readonly State<string> _address = new(""), _name = new("");
    readonly State<Naming> _naming = new(Naming.None);
    readonly State<List<RemoteFile>?> _deleting = new(null);
    readonly State<string?> _dropTarget = new(null), _dropHint = new(null); // 会放进哪个文件夹
    readonly State<List<RemoteFile>?> _fetch = new(null); // 拖出去没有成功的，可以先取回本机
    readonly HoverTimer _hover;
    readonly EdgeScroller _scroller;

    public FilePanel() => (_hover, _scroller) = (new(Dispatcher), new(Dispatcher));

    AwAUI.Threading.IDispatcher? Dispatcher() => Root?.Host?.Dispatcher;

    protected override void OnUnmount() => EndDrag();
    string _shownPath = "";

    string Parent => SshFiles.Parent(Browser.Path);

    StorageProvider Files => Root!.Host!.Platform.Files;

    /// <summary>换了目录后地址栏跟着变，用户正在输入时不动它。</summary>
    State<string> Address
    {
        get
        {
            if (_shownPath != Browser.Path) _address.Value = _shownPath = Browser.Path;
            return _address;
        }
    }

    void Click(RemoteFile file, KeyModifiers modifiers)
    {
        Reset();
        Browser.Select(file, (modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0);
    }

    void Open(RemoteFile file)
    {
        Reset();
        Browser.OpenItem(file);
    }

    void Reset() => (_naming.Value, _deleting.Value) = (Naming.None, null);

    void StartNaming(Naming naming)
    {
        _deleting.Value = null;
        _naming.Value = _naming.Value == naming ? Naming.None : naming;
        _name.Value = naming == Naming.Rename ? Browser.Selection[0].Name : "";
    }

    async void FinishNaming()
    {
        string name = _name.Value.Trim();
        bool ok = _naming.Value == Naming.Rename
            ? Browser.Selection is [var file] && (file.Name == name || await Browser.Rename(file, name))
            : await Browser.CreateDirectory(name);
        if (ok) Reset();
    }

    async void Delete()
    {
        if (_deleting.Value is not { } targets) return;
        Reset();
        await Browser.Delete(targets);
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

    void Upload(IEnumerable<string?> paths)
    {
        Reset();
        Browser.Upload([.. paths.OfType<string>()]);
    }

    // ---------------------------------------------------------------- 拖进来

    void DragOver(DragEvent e) => DragOver(e, null);

    /// <param name="folder">拖到了这个文件夹（列表里的，或“上一级”）上；null 表示当前文件夹。</param>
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
        Reset();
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
        if (Math.Abs(e.Position.X - _grabbedAt.X) + Math.Abs(e.Position.Y - _grabbedAt.Y) < MainPage.DragThreshold) return;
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
            if (StartDrag is not null) await StartDrag(Browser.ForDragging(files), from);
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

    string RowClass(RemoteFile file) =>
        "file" + (Browser.IsSelected(file) ? " selected" : "") + (_dropTarget.Value == file.Path ? " target" : "");

    static string Detail(RemoteFile file) => $"{file.Modified:yyyy-MM-dd HH:mm}" + (file.IsDirectory ? "" : " · " + FileBrowser.SizeText(file.Size)) + (file.IsLink ? " · 链接" : "");

    static string Detail(FileTransfer t) =>
        t.IsFinished ? t.Result
        : t.Result.Length > 0 ? t.Result
        : t.Total > 0 ? $"{FileBrowser.SizeText(t.Done)} / {FileBrowser.SizeText(t.Total)}" : FileBrowser.SizeText(t.Done);
}
