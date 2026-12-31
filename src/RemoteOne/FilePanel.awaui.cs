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

    /// <summary>开始把文件拖到别的程序，返回是否开始了；null 表示这个系统上不支持。</summary>
    public Func<IReadOnlyList<DraggedFile>, bool>? StartDrag { get; set; }

    readonly State<string> _address = new(""), _name = new("");
    readonly State<Naming> _naming = new(Naming.None);
    readonly State<List<RemoteFile>?> _deleting = new(null);
    readonly State<bool> _isDropTarget = new(false);
    readonly State<RemoteFile?> _dropFolder = new(null);
    string _shownPath = "";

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

    void Upload(IEnumerable<string?> paths, RemoteFile? folder = null)
    {
        Reset();
        Browser.Upload([.. paths.OfType<string>()], folder);
    }

    /// <param name="folder">拖到了列表里的这个文件夹上；null 表示当前文件夹。</param>
    void DragOver(DragEvent e, RemoteFile? folder)
    {
        bool accepts = Browser.IsReady && FileBrowser.LocalPaths(e.Data).Count > 0;
        e.Effect = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        _isDropTarget.Value = accepts;
        _dropFolder.Value = accepts ? folder : null;
        e.StopPropagation();
    }

    void EndDrag() => (_isDropTarget.Value, _dropFolder.Value) = (false, null);

    void Drop(DragEvent e, RemoteFile? folder)
    {
        EndDrag();
        e.StopPropagation();
        Upload(FileBrowser.LocalPaths(e.Data), folder);
    }

    // ---------------------------------------------------------------- 拖出去

    RemoteFile? _grabbed;
    Point _grabbedAt;

    void Grab(PointerEvent e, RemoteFile file)
    {
        if (StartDrag is not null && e.Button == PointerButtons.Left) (_grabbed, _grabbedAt) = (file, e.Position);
    }

    void Release() => _grabbed = null;

    /// <summary>拖的是选中的文件之一时，选中的一起拖；否则只拖这一个。</summary>
    void DragOut(PointerEvent e)
    {
        if (_grabbed is not { } file) return;
        if ((e.Buttons & PointerButtons.Left) == 0) { Release(); return; }
        if (Math.Abs(e.Position.X - _grabbedAt.X) + Math.Abs(e.Position.Y - _grabbedAt.Y) < MainPage.DragThreshold) return;
        Release();
        // 之后的鼠标事件归系统，框架收不到松开。不释放的话，下一次点击会算到这一行上
        for (var element = e.Target as Element; element is not null; element = element.Parent)
            if (element.HasPointerCapture(e.PointerId)) element.ReleasePointerCapture(e.PointerId);
        if (!Browser.IsSelected(file)) Browser.Select(file, add: false);
        StartDrag?.Invoke(Browser.ForDragging(Browser.Selection));
    }

    string RowClass(RemoteFile file) =>
        "file" + (Browser.IsSelected(file) ? " selected" : "") + (_dropFolder.Value?.Path == file.Path ? " target" : "");

    static string Detail(RemoteFile file) => $"{file.Modified:yyyy-MM-dd HH:mm}" + (file.IsDirectory ? "" : " · " + FileBrowser.SizeText(file.Size)) + (file.IsLink ? " · 链接" : "");

    static string Detail(FileTransfer t) =>
        t.IsFinished ? t.Result
        : t.Result.Length > 0 ? t.Result
        : t.Total > 0 ? $"{FileBrowser.SizeText(t.Done)} / {FileBrowser.SizeText(t.Total)}" : FileBrowser.SizeText(t.Done);
}
