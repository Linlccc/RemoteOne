using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteOne.Core.Ssh;

/// <summary>SSH 命令行，基于 SSH.NET。</summary>
/// <param name="forwards">登录后打开的端口转发；打不开的只在终端里说明，不影响使用。</param>
public sealed class SshSession(SshTarget target, ServerIdentity identity, IReadOnlyList<PortForward>? forwards = null) : TerminalSession
{
    internal static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    readonly Lock _gate = new();
    Channel<Action<ShellStream>>? _input; // 连上之后才有；由一个任务按顺序发送
    int _columns = 80, _rows = 24;
    SshRoute? _route; // 连上之后才有

    public override void Write(byte[] input)
    {
        if (input.Length > 0) Send(shell =>
        {
            shell.Write(input, 0, input.Length);
            shell.Flush();
        });
    }

    public override void Resize(int columns, int rows)
    {
        if (columns < 1 || rows < 1) return;
        lock (_gate)
        {
            if ((_columns, _rows) == (columns, rows)) return;
            (_columns, _rows) = (columns, rows);
            _input?.Writer.TryWrite(shell => shell.ChangeWindowSize((uint)columns, (uint)rows, 0, 0));
        }
    }

    void Send(Action<ShellStream> action)
    {
        lock (_gate) _input?.Writer.TryWrite(action);
    }

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        using var route = new SshRoute(target, identity);
        var client = await route.ConnectAsync(info => new SshClient(info), text => Show(text, ct), ct);

        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ErrorOccurred += (_, e) => failed.TrySetResult(e.Exception);
        client.KeepAliveInterval = KeepAlive;
        using var closing = new Closing(client);

        StartForwards(client, ct);
        (int columns, int rows) = Size();
        ShellStream shell;
        try { shell = client.CreateShellStream("xterm-256color", (uint)columns, (uint)rows, 0, 0, 64 * 1024); }
        catch (SshException e) { throw new RemoteSessionException("服务器没有打开命令行：" + e.Message, e) { IsNetworkFailure = !client.IsConnected }; }
        using (shell)
        // 让阻塞着的读写返回。Dispose 会等服务器一小会儿，不能占用发出取消的界面线程
        using (ct.Register(() => Task.Run(shell.Dispose)))
        {
            // 连接出错时 SSH.NET 只通知，不会结束 ShellStream
            _ = failed.Task.ContinueWith(_ => shell.Dispose(), TaskScheduler.Default);
            shell.Closed += (_, _) => closed.TrySetResult();
            var input = Channel.CreateUnbounded<Action<ShellStream>>(new() { SingleReader = true });
            lock (_gate)
            {
                (_input, _route) = (input, route);
                if ((columns, rows) != (_columns, _rows)) // 连接期间窗口又变了
                    input.Writer.TryWrite(s => s.ChangeWindowSize((uint)_columns, (uint)_rows, 0, 0));
            }
            var sending = Task.Factory.StartNew(() => SendLoop(shell, input.Reader), TaskCreationOptions.LongRunning);
            try
            {
                Raise(new SessionConnected(target.Host));
                await ReadLoopAsync(shell, ct);
            }
            finally
            {
                lock (_gate) (_input, _route) = (null, null);
                input.Writer.Complete();
            }
            await sending;
        }
        ct.ThrowIfCancellationRequested();

        // 用户在远端退出时服务器会关闭通道；否则就是连接断了
        await Task.WhenAny(closed.Task, failed.Task, Task.Delay(TimeSpan.FromSeconds(2), ct));
        if (closed.Task.IsCompleted) return;
        string reason = failed.Task.IsCompleted ? "网络错误：" + (await failed.Task).Message : "远端关闭了连接";
        throw new RemoteSessionException(reason) { IsNetworkFailure = true };
    }

    sealed class Closing(SshClient client) : IDisposable
    {
        public void Dispose() => SshRoute.Disconnect(client);
    }

    /// <summary>另外登录一次用来传输文件。会话还没连上或已经断开时抛 <see cref="RemoteSessionException"/>。</summary>
    public async Task<SshFiles> OpenFilesAsync(CancellationToken ct)
    {
        SshRoute? route;
        lock (_gate) route = _route;
        if (route is null) throw new RemoteSessionException("还没有连接");
        try { return new SshFiles(await route.ConnectAsync(info => new SftpClient(info), null, ct)); }
        catch (RemoteSessionException e) when (e.InnerException is SshException and not (SshConnectionException or SshAuthenticationException or SshOperationTimeoutException))
        {
            throw new RemoteSessionException("服务器没有打开文件传输（SFTP）", e);
        }
    }

    void Show(string text, CancellationToken ct) => _ = ReceiveAsync(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\r\n")), ct);

    void StartForwards(SshClient client, CancellationToken ct)
    {
        foreach (var forward in forwards ?? [])
        {
            try
            {
                ForwardedPort port = forward.Kind switch
                {
                    PortForwardKind.Local => new ForwardedPortLocal("127.0.0.1", (uint)forward.ListenPort, forward.Host, (uint)forward.Port),
                    PortForwardKind.Remote => new ForwardedPortRemote("127.0.0.1", (uint)forward.ListenPort, forward.Host, (uint)forward.Port),
                    _ => new ForwardedPortDynamic("127.0.0.1", (uint)forward.ListenPort),
                };
                client.AddForwardedPort(port); // 随 client 一起关闭
                port.Start();
            }
            catch (Exception e) when (e is SshException or SocketException or ArgumentException or InvalidOperationException)
            {
                string reason = e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ? "端口已被占用"
                    : e is SocketException { SocketErrorCode: SocketError.AccessDenied } ? "没有权限使用这个端口"
                    : forward.Kind == PortForwardKind.Remote && e is SshException ? "服务器不允许，或端口已被占用" : e.Message;
                Show($"\e[33m端口转发没有打开（{forward}）：{reason}\e[0m\n", ct);
            }
        }
    }

    (int Columns, int Rows) Size()
    {
        lock (_gate) return (_columns, _rows);
    }

    async Task ReadLoopAsync(ShellStream shell, CancellationToken ct)
    {
        // ShellStream 自己的缓冲没有上限，所以界面跟不上时要拦住 SSH.NET 的接收线程
        using var room = new ManualResetEventSlim(true);
        shell.DataReceived += (_, _) =>
        {
            try { room.Wait(ct); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        };
        var buffer = new byte[32 * 1024];
        for (int read; (read = shell.Read(buffer, 0, buffer.Length)) > 0;)
        {
            var receiving = ReceiveAsync(buffer[..read], ct);
            if (receiving.IsCompletedSuccessfully) continue;
            room.Reset();
            try { await receiving; }
            finally { room.Set(); }
        }
    }

    static void SendLoop(ShellStream shell, ChannelReader<Action<ShellStream>> input)
    {
        try
        {
            while (input.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                while (input.TryRead(out var action)) action(shell);
        }
        catch (Exception e) when (e is SshException or ObjectDisposedException or IOException or SocketException or InvalidOperationException) { } // 断开的原因由读取的一方报告
    }
}
