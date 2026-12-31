using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>
/// 从文件面板拖起来的服务器文件。拖动本身由系统进行，系统只认识“文件名和以后再给的内容”，
/// 所以拖回自己的窗口（可以是另一个标签或另一个窗口）时，从这里取原来的那些文件。
/// </summary>
public sealed record RemoteDrag(FileBrowser Browser, List<RemoteFile> Files)
{
    /// <summary>正在拖的；没有拖或拖的是别的程序的东西时为 null。</summary>
    public static RemoteDrag? Current { get; internal set; }

    /// <summary>同一台服务器上按住 Option（其他系统是 Ctrl）时复制，否则移动。</summary>
    public static bool WantsCopy(DragEvent e) =>
        (e.AllowedEffects & DragDropEffects.Move) == 0 || (e.Modifiers & (OperatingSystem.IsMacOS() ? KeyModifiers.Alt : KeyModifiers.Control)) != 0;
}

/// <summary>拖出去的一个文件或文件夹。</summary>
/// <param name="WriteAsync">松手后调用，把内容写到给出的完整路径；返回是否成功。</param>
/// <param name="ListAsync">列出它和它里面的一切，供只收数据流的系统（Windows）使用。</param>
public sealed record DraggedFile(string Name, bool IsDirectory, Func<string, Task<bool>> WriteAsync, Func<Task<List<DraggedContent>>> ListAsync);

/// <param name="Path">相对路径，用 / 隔开，从拖着的文件或文件夹自己的名字开始。</param>
/// <param name="Open">取内容，文件夹没有。</param>
public sealed record DraggedContent(string Path, bool IsDirectory, long Size, DateTime Modified, Func<Stream>? Open);

/// <summary>拖到窗口里的东西是什么。</summary>
internal static class Dragged
{
    public static bool HasFiles(DataTransfer data) => RemoteDrag.Current is not null || FileBrowser.LocalPaths(data).Count > 0 || PromisedFiles.Count(data) > 0;

    /// <summary>说明里用的名称，例如“a.txt”或 3 个文件。</summary>
    public static string Describe(DataTransfer data)
    {
        List<string> names = RemoteDrag.Current is { } remote ? [.. remote.Files.Select(f => f.Name)] : [.. FileBrowser.LocalPaths(data).Select(FileBrowser.NameOf)];
        return names switch
        {
            [] => $"{Math.Max(PromisedFiles.Count(data), 1)} 个文件",
            [var only] => $"“{only}”",
            _ => $"{names.Count} 个文件",
        };
    }

    /// <summary>拖的是文字或网址时的内容，文件不算。</summary>
    public static string? Text(DataTransfer data) =>
        HasFiles(data) ? null
        : data.Text is { Length: > 0 } text ? text
        : data.Uris.FirstOrDefault(u => !u.IsFile)?.OriginalString;
}

/// <summary>
/// 别的程序拖来的、还没存成文件的内容（照片、邮件附件）：先让对方写进临时文件夹。
/// 每个系统的做法不同，由 <see cref="Source"/> 提供；为 null 时不支持。
/// </summary>
internal static class PromisedFiles
{
    internal interface ISource
    {
        int Count(DataTransfer data);

        /// <summary>在放下的事件里调用；写完后给出各个文件的位置。</summary>
        Task<List<string>> ReceiveAsync(string directory);
    }

    public static ISource? Source { get; set; }

    public static int Count(DataTransfer data)
    {
        if (Source is null || data.Files.Count > 0) return 0;
        try { return Source.Count(data); }
        catch (Exception) { return 0; } // 在系统的回调里，不能抛出去
    }

    public static Task<List<string>> ReceiveAsync()
    {
        try { return Source!.ReceiveAsync(TemporaryFiles.NewFolder()); }
        catch (Exception e) { return Task.FromException<List<string>>(e); }
    }
}

/// <summary>中转用的临时文件，程序退出时删除；上次异常退出留下的在启动时删除。</summary>
internal static class TemporaryFiles
{
    static readonly string s_root = Path.Combine(Path.GetTempPath(), "RemoteOne"), s_own = Path.Combine(s_root, Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));

    public static string NewFolder() => Directory.CreateDirectory(Path.Combine(s_own, Guid.NewGuid().ToString("N"))).FullName;

    public static void Clean()
    {
        Delete(s_own);
        if (!Directory.Exists(s_root)) return;
        foreach (string folder in Directory.GetDirectories(s_root))
            if (int.TryParse(Path.GetFileName(folder).Split('-')[0], out int id) && id != Environment.ProcessId && !IsRunning(id)) Delete(folder);
    }

    static bool IsRunning(int id)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById(id); return !process.HasExited; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
    }

    public static void Delete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 不在了，或别的程序还开着
    }
}

/// <summary>拖着东西在同一个地方停够一会儿才做的事，例如打开文件夹、切换标签。只在界面线程上使用。</summary>
internal sealed class HoverTimer(Func<IDispatcher?> dispatcher)
{
    static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(700);

    object? _place;
    Timer? _timer;

    /// <param name="place">停留的地方；和上次不同时重新计时，为 null 时取消。</param>
    public void Over(object? place, Action act)
    {
        if (Equals(place, _place)) return;
        Cancel();
        if (place is null || dispatcher() is not { } ui) return;
        _place = place;
        Timer? timer = null;
        timer = _timer = new Timer(_ => ui.Post(() =>
        {
            if (timer is null || !ReferenceEquals(timer, _timer)) return;
            timer.Dispose();
            _timer = null; // _place 留着：停着不动时不重复做
            act();
        }), null, Timeout.Infinite, Timeout.Infinite);
        timer.Change(Delay, Timeout.InfiniteTimeSpan);
    }

    public void Cancel()
    {
        _timer?.Dispose();
        (_timer, _place) = (null, null);
    }
}

/// <summary>拖到列表的上下边缘时自动滚动。拖动途中鼠标不动也要继续滚，所以自己计时。只在界面线程上使用。</summary>
internal sealed class EdgeScroller(Func<IDispatcher?> dispatcher)
{
    const float Edge = 44, MaxStep = 14;
    static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(16);

    Element? _list;
    Timer? _timer;
    float _step;

    /// <param name="scrolled">滚动之后调用，指针下面已经换了东西。</param>
    public void Over(Element? list, Point at, Action? scrolled = null)
    {
        _step = list is null ? 0 : StepAt(list.GetBoundingClientRect(), at);
        if (_step == 0 || list?.ScrollController is not { MaxOffset.Y: > 0 } || dispatcher() is not { } ui) { Stop(); return; }
        _list = list;
        if (_timer is not null) return;
        Timer? timer = null;
        timer = _timer = new Timer(_ => ui.Post(() =>
        {
            if (timer is null || !ReferenceEquals(timer, _timer) || _list?.ScrollController is not { } scroll) return;
            double next = Math.Clamp(scroll.OffsetY + _step, 0, scroll.MaxOffset.Y);
            if (next == scroll.OffsetY) return;
            scroll.JumpTo(scroll.OffsetX, next);
            scrolled?.Invoke();
        }), null, Interval, Interval);
    }

    internal static float StepAt(Rect box, Point at)
    {
        if (at.X < box.X || at.X > box.X + box.Width || at.Y < box.Y || at.Y > box.Y + box.Height) return 0;
        float edge = (float)Math.Min(Edge, box.Height / 4), top = (float)(at.Y - box.Y), bottom = (float)(box.Y + box.Height - at.Y);
        return top < edge ? -MaxStep * (1 - top / edge) : bottom < edge ? MaxStep * (1 - bottom / edge) : 0;
    }

    public void Stop()
    {
        _timer?.Dispose();
        (_timer, _list) = (null, null);
    }
}
