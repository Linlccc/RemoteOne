using System.Diagnostics;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>一次上传或下载，排队依次进行。</summary>
public sealed class FileTransfer(string name, bool isUpload, long total)
{
    readonly State<long> _done = new(0);
    readonly State<string> _result = new("等待中");
    readonly State<bool> _isFinished = new(false), _isFailed = new(false);
    internal CancellationTokenSource Stop { get; } = new();

    public string Name => name;
    public bool IsUpload => isUpload;

    /// <summary>总字节数，下载文件夹时事先不知道，为 0。</summary>
    public long Total => total;
    public long Done { get => _done.Value; internal set => _done.Value = value; }
    public string Result { get => _result.Value; internal set => _result.Value = value; }
    public bool IsFinished { get => _isFinished.Value; internal set => _isFinished.Value = value; }
    public bool IsFailed { get => _isFailed.Value; internal set => _isFailed.Value = value; }
    public double Fraction => IsFinished && !IsFailed ? 1 : total > 0 ? Math.Clamp((double)Done / total, 0, 1) : 0;
}

/// <summary>
/// 一个标签的文件面板的内容。它属于标签而不是界面：切到别的标签时传输照常进行。
/// 只在界面线程上使用。
/// </summary>
public sealed class FileBrowser(Func<CancellationToken, Task<SshFiles>> connect, Action<Action> post) : IDisposable
{
    /// <summary>一次最多显示这么多，文件再多时用筛选。</summary>
    public const int MaxShown = 500;

    const int ProgressMilliseconds = 100;

    readonly State<string> _path = new(""), _error = new(""), _filter = new("");
    readonly State<List<RemoteFile>> _items = new([]);
    readonly State<HashSet<string>> _selected = new([]);
    readonly State<bool> _isBusy = new(false);
    readonly State<List<FileTransfer>> _transfers = new([]);
    readonly State<(List<string> Paths, string Directory, string Question)?> _pendingUpload = new(null);
    readonly SemaphoreSlim _queue = new(1, 1);
    readonly CancellationTokenSource _stop = new();
    SshFiles? _files;
    int _request;
    List<string> _dropped = []; // 还没连上时拖进来的，连上后再传

    public string Path => _path.Value;
    public string Error { get => _error.Value; private set => _error.Value = value; }
    public bool IsBusy => _isBusy.Value;
    public bool IsReady => _path.Value.Length > 0;
    public string Filter { get => _filter.Value; set => _filter.Value = value; }
    public List<FileTransfer> Transfers => _transfers.Value;
    public List<RemoteFile> Matches => [.. _items.Value.Where(f => f.Name.Contains(Filter.Trim(), StringComparison.CurrentCultureIgnoreCase))];

    /// <summary>选中而且没有被筛掉的，操作只对看得见的生效。</summary>
    public List<RemoteFile> Selection => [.. Matches.Where(f => _selected.Value.Contains(f.Name))];

    /// <summary>要覆盖服务器上的文件时先问用户。</summary>
    public string? UploadQuestion => _pendingUpload.Value?.Question;

    public bool IsSelected(RemoteFile file) => _selected.Value.Contains(file.Name);

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var transfer in Transfers) transfer.Stop.Cancel();
        if (_files is { } files) _ = Task.Run(files.Dispose); // 断开要等服务器一小会儿
    }

    /// <param name="path">重连后回到原来的目录；不在了就用登录目录。</param>
    public async void Open(string? path = null)
    {
        _isBusy.Value = true;
        try
        {
            var files = await connect(_stop.Token);
            if (_stop.IsCancellationRequested) { _ = Task.Run(files.Dispose); return; }
            _files = files;
        }
        catch (Exception e)
        {
            if (!_stop.IsCancellationRequested) (Error, _isBusy.Value, _dropped) = ("打不开文件传输：" + e.Message, false, []);
            return;
        }
        if (string.IsNullOrEmpty(path) || !await Show(path)) await Show(_files.Home);
        if (IsReady && _dropped is { Count: > 0 } dropped)
        {
            _dropped = [];
            Upload(dropped);
        }
    }

    public async void Go(string path) => await Show(path.Trim());

    public void Up() => Go(SshFiles.Parent(Path));

    public void Refresh() => Go(Path);

    /// <summary>读不到时留在原来的目录。</summary>
    async Task<bool> Show(string path)
    {
        if (_files is null || path.Length == 0) return false;
        int request = ++_request;
        _isBusy.Value = true;
        try
        {
            var items = await _files.ListAsync(path, _stop.Token);
            if (request != _request) return true; // 又点了别的
            if (path != Path) (Filter, _selected.Value) = ("", []);
            path = path.Length > 1 ? path.TrimEnd('/') : path;
            (_items.Value, _path.Value, Error) = (items, path, "");
            return true;
        }
        catch (Exception e)
        {
            if (request == _request && !_stop.IsCancellationRequested) Error = $"打不开 {path}：{e.Message}";
            return false;
        }
        finally { if (request == _request) _isBusy.Value = false; }
    }

    /// <param name="add">按着 Ctrl 或 Command：在已有的选择上增减。</param>
    public void Select(RemoteFile file, bool add)
    {
        HashSet<string> next = add ? [.. _selected.Value] : [];
        if (!next.Remove(file.Name)) next.Add(file.Name);
        _selected.Value = next;
    }

    public void OpenItem(RemoteFile file)
    {
        if (file.IsDirectory) Go(file.Path);
    }

    // ---------------------------------------------------------------- 修改

    public Task<bool> CreateDirectory(string name) => Change(name, files => files.CreateDirectoryAsync(SshFiles.Combine(Path, name)), "新建文件夹失败");

    public Task<bool> Rename(RemoteFile file, string name) => Change(name, files => files.RenameAsync(file, SshFiles.Combine(Path, name)), "改名失败");

    public Task<bool> Delete(List<RemoteFile> targets) => Change("-", async files =>
    {
        foreach (var file in targets) await files.DeleteAsync(file, _stop.Token);
    }, "删除失败");

    async Task<bool> Change(string name, Func<SshFiles, Task> action, string failure)
    {
        if (_files is null) return false;
        if (name.Length == 0 || name is "." or ".." || name.Contains('/')) { Error = "名称不能为空，也不能含有 /"; return false; }
        string error = "";
        _isBusy.Value = true;
        try { await action(_files); }
        catch (Exception e) { error = $"{failure}：{e.Message}"; }
        if (_stop.IsCancellationRequested) return false;
        await Show(Path); // 失败时也可能已经改了一部分
        if (error.Length > 0) Error = error;
        return error.Length == 0;
    }

    // ---------------------------------------------------------------- 传输

    /// <summary>拖进来的本机文件和文件夹。</summary>
    public static List<string> LocalPaths(DataTransfer data) =>
        [.. data.Files.Select(f => f.Path).Concat(data.Uris.Where(u => u.IsFile).Select(u => u.LocalPath)).OfType<string>().Where(p => p.Length > 0).Distinct()];

    /// <summary>上传到当前文件夹或 <paramref name="folder"/>；会覆盖已有的内容时先问。</summary>
    public async void Upload(List<string> paths, RemoteFile? folder = null)
    {
        paths = [.. paths.Where(p => File.Exists(p) || Directory.Exists(p))];
        if (paths.Count == 0) return;
        if (_files is null || !IsReady) { _dropped.AddRange(paths); return; }
        string directory = folder?.Path ?? Path;
        var items = _items.Value;
        if (folder is not null)
        {
            try { items = await _files.ListAsync(directory, _stop.Token); }
            catch (Exception e)
            {
                if (!_stop.IsCancellationRequested) Error = $"打不开 {directory}：{e.Message}";
                return;
            }
        }
        List<string> existing = [.. paths.Select(NameOf).Where(n => items.Exists(f => f.Name == n))];
        string where = folder is null ? "这里" : $"“{folder.Name}”里";
        if (existing.Count == 0) StartUpload(paths, directory);
        else _pendingUpload.Value = (paths, directory, existing.Count == 1 ? $"{where}已经有“{existing[0]}”，要覆盖吗？" : $"{where}已经有 {existing.Count} 个同名的文件或文件夹，要覆盖吗？");
    }

    static string NameOf(string path) => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path));

    public void AnswerUpload(bool overwrite)
    {
        var pending = _pendingUpload.Value;
        _pendingUpload.Value = null;
        if (overwrite && pending is { } upload) StartUpload(upload.Paths, upload.Directory);
    }

    async void StartUpload(List<string> paths, string directory)
    {
        foreach (string path in paths)
            _ = Transfer(new(NameOf(path), isUpload: true, await Task.Run(() => SshFiles.LocalSize(path))), async (files, progress, ct) =>
            {
                await files.UploadAsync(path, directory, progress, ct);
                return "已上传";
            }, directory);
    }

    public void Download(List<RemoteFile> targets, string directory)
    {
        foreach (var file in targets)
            _ = Transfer(new(file.Name, isUpload: false, file.IsDirectory ? 0 : file.Size), async (files, progress, ct) =>
                "已保存为 " + System.IO.Path.GetFileName(await files.DownloadAsync(file, directory, progress, ct)));
    }

    /// <summary>可以拖到别的程序里的文件，松手后才下载，进度和取消跟普通下载一样。</summary>
    public List<DraggedFile> ForDragging(List<RemoteFile> targets) => [.. targets.Select(file => new DraggedFile(SshFiles.LocalName(file.Name), file.IsDirectory,
        path => Transfer(new(file.Name, isUpload: false, file.IsDirectory ? 0 : file.Size), async (files, progress, ct) =>
        {
            await files.DownloadToAsync(file, path, progress, ct);
            return "已保存为 " + System.IO.Path.GetFileName(path);
        })))];

    /// <returns>是否成功。失败的原因显示在传输列表里，不抛异常。</returns>
    async Task<bool> Transfer(FileTransfer transfer, Func<SshFiles, Action<long>, CancellationToken, Task<string>> run, string? refresh = null)
    {
        _transfers.Value = [.. Transfers, transfer];
        var ct = transfer.Stop.Token;
        long done = 0, shown = Stopwatch.GetTimestamp();
        bool entered = false, failed = false;
        string result;
        try
        {
            await _queue.WaitAsync(ct);
            entered = true;
            transfer.Result = "";
            result = await run(_files!, bytes =>
            {
                long now = Interlocked.Add(ref done, bytes), last = Volatile.Read(ref shown);
                if (Stopwatch.GetElapsedTime(last).TotalMilliseconds < ProgressMilliseconds
                    || Interlocked.CompareExchange(ref shown, Stopwatch.GetTimestamp(), last) != last) return;
                post(() => { if (!transfer.IsFinished) transfer.Done = Math.Max(transfer.Done, now); });
            }, ct);
        }
        catch (OperationCanceledException) { (failed, result) = (true, "已取消"); }
        catch (Exception e) { (failed, result) = (true, e.Message); }
        finally { if (entered) _queue.Release(); }
        (transfer.Done, transfer.Result, transfer.IsFailed, transfer.IsFinished) = (Volatile.Read(ref done), result, failed, true);
        if (refresh is not null && refresh == Path && !_stop.IsCancellationRequested) Refresh();
        return !failed;
    }

    public void Cancel(FileTransfer transfer) => transfer.Stop.Cancel();

    public bool HasFinished => Transfers.Exists(t => t.IsFinished);

    public void ClearFinished() => _transfers.Value = [.. Transfers.Where(t => !t.IsFinished)];

    public static string SizeText(long bytes) => bytes switch
    {
        < 1000 => $"{bytes} B",
        < 1_000_000 => $"{bytes / 1e3:0.#} KB",
        < 1_000_000_000 => $"{bytes / 1e6:0.#} MB",
        _ => $"{bytes / 1e9:0.##} GB",
    };
}
