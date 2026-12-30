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
        Screen.Resize(columns, rows);
        Session.Resize(columns, rows);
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
