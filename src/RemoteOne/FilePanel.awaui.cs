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

    readonly State<string> _address = new(""), _name = new("");
    readonly State<Naming> _naming = new(Naming.None);
    readonly State<List<RemoteFile>?> _deleting = new(null);
    readonly State<bool> _isDropTarget = new(false);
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

    void Upload(IEnumerable<string?> paths)
    {
        Reset();
        Browser.Upload([.. paths.OfType<string>().Where(p => File.Exists(p) || Directory.Exists(p)).Distinct()]);
    }

    void DragOver(DragEvent e)
    {
        bool accepts = Browser.IsReady && (e.Data.Files.Count > 0 || e.Data.Uris.Any(u => u.IsFile));
        e.Effect = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        _isDropTarget.Value = accepts;
    }

    void Drop(DragEvent e)
    {
        _isDropTarget.Value = false;
        Upload(e.Data.Files.Select(f => f.Path).Concat(e.Data.Uris.Where(u => u.IsFile).Select(u => u.LocalPath)));
    }

    static string Detail(RemoteFile file) => $"{file.Modified:yyyy-MM-dd HH:mm}" + (file.IsDirectory ? "" : " · " + FileBrowser.SizeText(file.Size)) + (file.IsLink ? " · 链接" : "");

    static string Detail(FileTransfer t) =>
        t.IsFinished ? t.Result
        : t.Result.Length > 0 ? t.Result
        : t.Total > 0 ? $"{FileBrowser.SizeText(t.Done)} / {FileBrowser.SizeText(t.Total)}" : FileBrowser.SizeText(t.Done);
}
