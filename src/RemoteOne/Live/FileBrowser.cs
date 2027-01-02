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

    /// <summary>下载好的文件在本机的位置，可以从传输列表里拖到别的程序。</summary>
    public string? LocalPath { get; internal set; }
    public double Fraction => IsFinished && !IsFailed ? 1 : total > 0 ? Math.Clamp((double)Done / total, 0, 1) : 0;
}

/// <summary>目标位置已经有同名的东西时怎么办。</summary>
public enum Conflict { Overwrite, KeepBoth, Skip }

/// <param name="CanSkip">还有不重名的可以处理；全部重名时跳过等于取消。</param>
/// <param name="Answer">null 表示取消。</param>
public sealed record FileQuestion(string Text, bool CanOverwrite, bool CanSkip, Action<Conflict?> Answer);

/// <summary>
/// 一台设备上的文件。它属于会话而不是界面：切到别处时传输照常进行。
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
    readonly State<FileQuestion?> _question = new(null);
    readonly State<(string Text, List<(string From, string To)> Moves)?> _moved = new(null);
    readonly SemaphoreSlim _queue = new(1, 1);
    readonly CancellationTokenSource _stop = new();
    SshFiles? _files;
    int _request;
    string? _opening; // 正在打开、还没列出来的文件夹
    List<Action> _whenReady = []; // 还没连上时拖进来的，连上后再处理

    public string Path => _path.Value;
    public string Error { get => _error.Value; private set => _error.Value = value; }
    public bool IsBusy => _isBusy.Value;
    public bool IsReady => _path.Value.Length > 0;
    public string Filter { get => _filter.Value; set => _filter.Value = value; }
    public List<FileTransfer> Transfers => _transfers.Value;
    public List<RemoteFile> Matches => [.. _items.Value.Where(f => f.Name.Contains(Filter.Trim(), StringComparison.CurrentCultureIgnoreCase))];

    /// <summary>选中而且没有被筛掉的，操作只对看得见的生效。</summary>
    public List<RemoteFile> Selection => [.. Matches.Where(f => _selected.Value.Contains(f.Name))];

    /// <summary>有同名的文件时先问用户。</summary>
    public FileQuestion? Question => _question.Value;

    /// <summary>刚移动了什么，可以撤销；没有时为 null。</summary>
    public string? Moved => _moved.Value?.Text;

    /// <summary>打开的结果：成功时为 null，否则是原因。用到一半断开时再来一次。</summary>
    public event Action<Exception?>? Opened;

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
            if (_stop.IsCancellationRequested) return;
            (Error, _isBusy.Value, _whenReady) = ("打不开文件传输：" + e.Message, false, []);
            Opened?.Invoke(e);
            return;
        }
        if (string.IsNullOrEmpty(path) || !await Show(path)) await Show(_files.Home);
        if (_stop.IsCancellationRequested) return;
        if (!IsReady) { Opened?.Invoke(new RemoteSessionException(Error)); return; }
        Opened?.Invoke(null);
        var waiting = _whenReady;
        _whenReady = [];
        foreach (var action in waiting) action();
    }

    public async void Go(string path) => await Show(path.Trim());

    public void Up() => Go(SshFiles.Parent(Path));

    public void Refresh() => Go(Latest);

    /// <summary>用户最后要看的文件夹。自动刷新要用它，用 Path 会盖掉刚点的、还没打开的那个。</summary>
    string Latest => _opening ?? Path;

    /// <summary>读不到时留在原来的目录。</summary>
    async Task<bool> Show(string path)
    {
        if (_files is null || path.Length == 0) return false;
        int request = ++_request;
        _opening = path;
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
            if (_stop.IsCancellationRequested) return false;
            if (request == _request) Error = $"打不开 {path}：{e.Message}";
            if (IsReady && !_files.IsConnected) Opened?.Invoke(new RemoteSessionException("文件传输的连接断开了", e) { IsNetworkFailure = true });
            return false;
        }
        finally { if (request == _request) (_opening, _isBusy.Value) = (null, false); }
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

    // ---------------------------------------------------------------- 看一眼

    /// <summary>读出一个小文件的内容。</summary>
    public Task<byte[]> ReadAsync(RemoteFile file)
    {
        var files = _files ?? throw new RemoteSessionException("连接已断开");
        return Task.Run(async () =>
        {
            using var content = new MemoryStream();
            await using var stream = files.OpenRead(file, _stop.Token);
            await stream.CopyToAsync(content, _stop.Token);
            return content.ToArray();
        });
    }

    /// <summary>用新的内容替换这个文件。</summary>
    public async Task WriteAsync(RemoteFile file, byte[] content)
    {
        var files = _files ?? throw new RemoteSessionException("连接已断开");
        string folder = TemporaryFiles.NewFolder(), path = System.IO.Path.Combine(folder, "content");
        try
        {
            await File.WriteAllBytesAsync(path, content);
            await files.UploadAsync(path, file.Path, _ => { }, _stop.Token);
        }
        finally { TemporaryFiles.Delete(folder); }
        Refresh();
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
        await Show(Latest); // 失败时也可能已经改了一部分
        if (error.Length > 0) Error = error;
        return error.Length == 0;
    }

    // ---------------------------------------------------------------- 传输

    /// <summary>拖进来的本机文件和文件夹。</summary>
    public static List<string> LocalPaths(DataTransfer data) =>
        [.. data.Files.Select(f => f.Path).Concat(data.Uris.Where(u => u.IsFile).Select(u => u.LocalPath)).OfType<string>().Where(p => p.Length > 0).Distinct()];

    /// <summary>上传到 <paramref name="directory"/>，不填时是当前文件夹；有同名的先问。</summary>
    /// <param name="finished">全部结束（包括失败和取消）后调用。</param>
    public async void Upload(List<string> paths, string? directory = null, Action? finished = null)
    {
        if (_files is null || !IsReady) { _whenReady.Add(() => Upload(paths, directory, finished)); return; }
        paths = [.. paths.Where(p => File.Exists(p) || Directory.Exists(p))];
        string target = directory ?? Path;
        var placed = await Place(paths, NameOf, target, canOverwrite: true);
        List<Task> running = [];
        foreach (var (path, name) in placed)
        {
            long size = await Task.Run(() => SshFiles.LocalSize(path));
            running.Add(Transfer(new(name, isUpload: true, size), async (files, progress, ct) =>
            {
                await files.UploadAsync(path, SshFiles.Combine(target, name), progress, ct);
                return target == Path ? "已上传" : "已上传到 " + target;
            }, target));
        }
        await Task.WhenAll(running);
        finished?.Invoke();
    }

    /// <summary>从另一台服务器（或这一台的别处）复制过来，不经过本机的硬盘。</summary>
    public async void CopyFrom(FileBrowser source, List<RemoteFile> targets, string? directory = null)
    {
        if (_files is null || !IsReady) { _whenReady.Add(() => CopyFrom(source, targets, directory)); return; }
        string target = directory ?? Path;
        foreach (var (file, name) in await Place(targets, f => f.Name, target, canOverwrite: source != this))
            _ = Transfer(new(name, isUpload: true, file.IsDirectory ? 0 : file.Size), async (files, progress, ct) =>
            {
                var from = source._files ?? throw new RemoteSessionException("原来的服务器已经断开");
                await from.CopyToAsync(file, files, SshFiles.Combine(target, name), progress, ct);
                return target == Path ? "已复制" : "已复制到 " + target;
            }, target);
    }

    /// <summary>
    /// 决定每一项在目标文件夹里叫什么；有同名的先问用户，取消或者连接断开时返回空的。
    /// </summary>
    async Task<List<(T Item, string Name)>> Place<T>(List<T> items, Func<T, string> nameOf, string directory, bool canOverwrite)
    {
        if (items.Count == 0) return [];
        List<RemoteFile> present;
        try { present = await _files!.ListAsync(directory, _stop.Token); }
        catch (Exception e)
        {
            if (!_stop.IsCancellationRequested) Error = $"打不开 {directory}：{e.Message}";
            return [];
        }
        HashSet<string> taken = [.. present.Select(f => f.Name)];
        List<string> existing = [.. items.Select(nameOf).Where(taken.Contains)];
        if (existing.Count == 0) return [.. items.Select(i => (i, nameOf(i)))];

        var answered = new TaskCompletionSource<Conflict?>();
        string where = directory == Path ? "这里" : $"“{NameOf(directory)}”里";
        _question.Value?.Answer(null); // 又拖了一次，前一次当作取消
        _question.Value = new(
            (existing.Count == 1 ? $"{where}已经有“{existing[0]}”" : $"{where}已经有 {existing.Count} 个同名的文件或文件夹") + "，怎么处理？",
            canOverwrite, existing.Count < items.Count, answer => { _question.Value = null; answered.TrySetResult(answer); });
        var choice = await answered.Task;
        List<(T, string)> result = [];
        if (choice is null || _stop.IsCancellationRequested) return result;
        foreach (var item in items)
        {
            string name = nameOf(item);
            if (taken.Contains(name))
            {
                if (choice == Conflict.Skip) continue;
                if (choice == Conflict.KeepBoth) name = SshFiles.UniqueName(name, taken.Contains);
            }
            taken.Add(name);
            result.Add((item, name));
        }
        return result;
    }

    internal static string NameOf(string path) => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    // ---------------------------------------------------------------- 拖放

    /// <summary>不能放进原来的文件夹，也不能放进自己里面。</summary>
    static bool CanMove(RemoteFile file, string directory) => SshFiles.Parent(file.Path) != directory && !IsInside(file, directory);

    static bool IsInside(RemoteFile file, string directory) => file.IsDirectory && (directory + "/").StartsWith(file.Path + "/", StringComparison.Ordinal);

    /// <summary>放到 <paramref name="directory"/> 会怎样；不能放时是 None。</summary>
    public DragDropEffects EffectOf(DragEvent e, string directory)
    {
        if (RemoteDrag.Current is not { } drag) return Dragged.HasFiles(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        if (drag.Browser != this) return DragDropEffects.Copy;
        return RemoteDrag.WantsCopy(e) ? drag.Files.Exists(f => IsInside(f, directory)) ? DragDropEffects.None : DragDropEffects.Copy
            : drag.Files.Exists(f => CanMove(f, directory)) ? DragDropEffects.Move : DragDropEffects.None;
    }

    /// <summary>放下：本机的文件上传，别的服务器的文件复制过来，自己的文件移动或复制。</summary>
    public void Drop(DragEvent e, string? directory = null) => Capture(e)(this, directory);

    /// <summary>
    /// 拖着的内容只在放下的事件里拿得到；要等一会儿才知道放到哪里时，先用它记下来。
    /// 目标文件夹不填时是当前文件夹，还没连上时等连上再定。
    /// </summary>
    public static Action<FileBrowser, string?> Capture(DragEvent e)
    {
        if (RemoteDrag.Current is { } drag)
        {
            bool copies = RemoteDrag.WantsCopy(e);
            return (to, directory) =>
            {
                if (drag.Browser != to || copies) to.CopyFrom(drag.Browser, drag.Files, directory);
                else to.Move(drag.Files, directory ?? to.Path);
            };
        }
        if (LocalPaths(e.Data) is { Count: > 0 } paths) return (to, directory) => to.Upload(paths, directory);
        if (PromisedFiles.Count(e.Data) == 0) return (_, _) => { };
        var receiving = PromisedFiles.ReceiveAsync();
        return (to, directory) => to.UploadPromised(receiving, directory);
    }

    async void UploadPromised(Task<List<string>> receiving, string? directory)
    {
        try
        {
            var paths = await receiving;
            if (paths.Count == 0) throw new IOException("对方没有给出文件");
            Upload(paths, directory, () => { foreach (string path in paths) TemporaryFiles.Delete(System.IO.Path.GetDirectoryName(path)!); });
        }
        catch (Exception e) { Error = "收不到拖进来的文件：" + e.Message; }
    }

    // ---------------------------------------------------------------- 移动

    /// <summary>移动到同一台服务器的另一个文件夹，可以撤销。</summary>
    public async void Move(List<RemoteFile> targets, string directory)
    {
        if (_files is null) return;
        targets = [.. targets.Where(f => CanMove(f, directory))];
        // 不提供覆盖：移动过去要先删掉原来的，那就没法撤销了
        var placed = await Place(targets, f => f.Name, directory, canOverwrite: false);
        if (placed.Count == 0) return;
        List<(string From, string To)> moves = [.. placed.Select(p => (p.Item.Path, SshFiles.Combine(directory, p.Name)))];
        _moved.Value = null;
        var done = await MoveAll(moves, "移动失败");
        if (done.Count > 0) _moved.Value = ((done.Count == 1 ? $"已把“{NameOf(done[0].From)}”" : $"已把 {done.Count} 项") + $"移动到 {directory}", done);
    }

    public async void UndoMove()
    {
        if (_moved.Value is not { } moved) return;
        _moved.Value = null;
        await MoveAll([.. moved.Moves.Select(m => (m.To, m.From))], "撤销失败");
    }

    public void ForgetMove() => _moved.Value = null;

    /// <returns>成功了的那些；出错时停下。</returns>
    async Task<List<(string From, string To)>> MoveAll(List<(string From, string To)> moves, string failure)
    {
        List<(string, string)> done = [];
        await Change("-", async files =>
        {
            foreach (var move in moves)
            {
                try { await files.MoveAsync(move.From, move.To); }
                catch (RemoteSessionException e) { throw new RemoteSessionException($"“{NameOf(move.From)}”{e.Message}", e); }
                done.Add(move);
            }
        }, failure);
        return done;
    }

    // ---------------------------------------------------------------- 下载

    /// <summary>下载到临时文件夹，用来再交给别的程序。有任何一个失败时返回 null。</summary>
    public async Task<List<string>?> DownloadTemporary(List<RemoteFile> targets)
    {
        string folder = TemporaryFiles.NewFolder();
        List<string> paths = [];
        foreach (var file in ForDragging(targets))
        {
            string path = System.IO.Path.Combine(folder, SshFiles.UniqueName(file.Name, n => paths.Contains(System.IO.Path.Combine(folder, n))));
            if (!await file.WriteAsync(path)) return null;
            paths.Add(path);
        }
        return paths;
    }

    public void Download(List<RemoteFile> targets, string directory)
    {
        foreach (var file in targets)
        {
            FileTransfer transfer = new(file.Name, isUpload: false, file.IsDirectory ? 0 : file.Size);
            _ = Transfer(transfer, async (files, progress, ct) =>
                "已保存为 " + System.IO.Path.GetFileName(transfer.LocalPath = await files.DownloadAsync(file, directory, progress, ct)));
        }
    }

    /// <summary>可以拖到别的程序里的文件，松手后才下载，进度和取消跟普通下载一样。</summary>
    public List<DraggedFile> ForDragging(List<RemoteFile> targets) =>
        [.. targets.Select(file => new DraggedFile(SshFiles.LocalName(file.Name), file.IsDirectory, path => DownloadTo(file, path), () => ListContents(file)))];

    Task<bool> DownloadTo(RemoteFile file, string path)
    {
        FileTransfer transfer = new(file.Name, isUpload: false, file.IsDirectory ? 0 : file.Size);
        return Transfer(transfer, async (files, progress, ct) =>
        {
            await files.DownloadToAsync(file, path, progress, ct);
            transfer.LocalPath = path;
            return "已保存为 " + System.IO.Path.GetFileName(path);
        });
    }

    Task<List<DraggedContent>> ListContents(RemoteFile file)
    {
        var files = _files ?? throw new RemoteSessionException("连接已断开");
        return Task.Run(async () => (await files.ListTreeAsync(file, _stop.Token))
            .ConvertAll(f => new DraggedContent(f.LocalPath, f.File.IsDirectory, f.File.IsDirectory ? 0 : f.File.Size, f.File.Modified,
                f.File.IsDirectory ? null : () => files.OpenRead(f.File, _stop.Token))));
    }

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
        if (refresh is not null && refresh == Latest && !_stop.IsCancellationRequested) Refresh();
        return !failed;
    }

    public void Cancel(FileTransfer transfer) => transfer.Stop.Cancel();

    /// <summary>还没传完的一共传了多少，没有时为 null；不知道大小的不算。</summary>
    public double? Progress => Transfers.FindAll(t => !t.IsFinished) is { Count: > 0 } running
        ? running.Sum(t => t.Total) is > 0 and var total ? (double)running.Sum(t => Math.Min(t.Done, t.Total)) / total : 0 : null;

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
