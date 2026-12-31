using System.Diagnostics;
using AwA.Arc.Terminal;
using AwAUI.Threading;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>
/// 一个命令行会话的屏幕内容。它属于标签而不是界面：切到别的标签时照常接收输出，切回来内容还在。
/// 除 <see cref="Post"/> 外都在界面线程上运行。
/// </summary>
public sealed class Terminal : IDisposable
{
    const int Scrollback = 10_000;

    /// <summary>每次处理输出最多占用界面线程这么久，剩下的排到后面，大量输出时界面仍能响应。</summary>
    const int StepMilliseconds = 8;

    readonly IDispatcher _dispatcher;
    int _posted;
    bool _disposed;

    public Terminal(TerminalSession session, IDispatcher dispatcher)
    {
        (Session, _dispatcher) = (session, dispatcher);
        session.OutputArrived += Post;
    }

    public TerminalSession Session { get; }

    internal ManagedVtBackend Screen { get; } = new(80, 24, Scrollback);

    public void Dispose()
    {
        _disposed = true;
        Session.OutputArrived -= Post;
        Screen.Dispose();
    }

    public void Resize(int columns, int rows)
    {
        if (_disposed) return;
        KeepTextInPlace(Screen.Rows - rows);
        Screen.Resize(columns, rows);
        Session.Resize(columns, rows);
    }

    /// <summary>
    /// 行数变少时，AwAUI.Arc.Terminal 0.3.11 总是把最上面的几行推进回滚区，哪怕下面都是空行，刚登录看到的内容就这样不见了。
    /// 所以先把底部的空行挪到最上面，让它推走的是空行。
    /// </summary>
    void KeepTextInPlace(int removed)
    {
        if (removed <= 0 || Screen.IsAlternateScreen) return;
        var frame = Screen.CaptureFrame();
        if (!frame.Scrollbar.IsAtBottom) return;
        int last = frame.Rows.Length - 1;
        while (last > frame.Cursor.Row && string.IsNullOrWhiteSpace(frame.Rows[last].GetPlainText())) last--;
        int blank = Math.Min(removed, frame.Rows.Length - 1 - last);
        if (blank > 0) Screen.Feed($"\e[{blank}T\e[{blank}B"); // 整屏下移，光标跟着
    }

    void Post()
    {
        if (Interlocked.Exchange(ref _posted, 1) == 0) _dispatcher.Post(Step);
    }

    void Step()
    {
        Volatile.Write(ref _posted, 0);
        if (_disposed) return;
        long start = Stopwatch.GetTimestamp();
        while (Session.TryRead(out byte[] output))
        {
            Screen.Feed(output);
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds < StepMilliseconds) continue;
            Post();
            return;
        }
    }
}
