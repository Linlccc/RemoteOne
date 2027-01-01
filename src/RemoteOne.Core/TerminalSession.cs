using System.Collections.Concurrent;

namespace RemoteOne.Core;

/// <summary>命令行会话。收到的字节先排队，由界面按自己的速度取走。</summary>
public abstract class TerminalSession : RemoteSession
{
    /// <summary>积压到这么多时不再接收，让对方等一等；否则界面来不及显示时内存会一直涨，Ctrl+C 也要很久才见效。</summary>
    const int MaxPending = 1 << 20;

    readonly ConcurrentQueue<byte[]> _output = new();
    readonly SemaphoreSlim _drained = new(0, 1);
    int _pending;

    /// <summary>把收到的内容另外记到文件里；null 表示不记录。</summary>
    public TerminalLog? Log { get; init; }

    /// <summary>有新的输出可取，在网络线程上触发。</summary>
    public event Action? OutputArrived;

    /// <summary>取走一段输出，没有时返回 false。</summary>
    public bool TryRead(out byte[] output)
    {
        if (!_output.TryDequeue(out output!)) return false;
        if (Interlocked.Add(ref _pending, -output.Length) < MaxPending && _drained.CurrentCount == 0)
        {
            try { _drained.Release(); }
            catch (SemaphoreFullException) { } // 另一个线程刚好也放行了
        }
        return true;
    }

    /// <summary>交给界面；积压太多时一直等到界面取走一些。</summary>
    protected async Task ReceiveAsync(byte[] output, CancellationToken cancellationToken)
    {
        Interlocked.Add(ref _pending, output.Length);
        _output.Enqueue(output);
        Log?.Write(output);
        OutputArrived?.Invoke();
        while (Volatile.Read(ref _pending) >= MaxPending) await _drained.WaitAsync(cancellationToken);
    }

    // 以下方法不阻塞，可在界面线程调用。

    /// <summary>发送按键或粘贴的内容；连接就绪之前的被忽略。</summary>
    public abstract void Write(byte[] input);

    /// <summary>告诉远端终端有多少列和行；连接就绪之前记下来，连上时使用。</summary>
    public abstract void Resize(int columns, int rows);
}
