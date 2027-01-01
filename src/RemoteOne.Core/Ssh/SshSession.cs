using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteOne.Core.Ssh;

/// <summary>SSH 命令行，基于 SSH.NET。</summary>
/// <param name="forwards">登录后打开的端口转发；打不开的只在终端里说明，不影响使用。</param>
/// <param name="forwardAgent">让服务器上的程序使用本机 ssh-agent 里的密钥；打不开时同样只说明。</param>
/// <param name="environment">登录时设置的环境变量，多个“名称=值”用分号或换行隔开；服务器可以不接受。</param>
/// <param name="startCommand">登录后自动输入的命令。</param>
public sealed class SshSession(SshTarget target, ServerIdentity identity, IReadOnlyList<PortForward>? forwards = null, bool forwardAgent = false,
    string environment = "", string startCommand = "") : TerminalSession
{
    static readonly TimeSpan DirectoryTimeout = TimeSpan.FromSeconds(3);

    readonly Lock _gate = new();
    Channel<Action<ShellStream>>? _input; // 连上之后才有；由一个任务按顺序发送
    int _columns = 80, _rows = 24;
    SshRoute? _route; // 连上之后才有
    SshClient? _client; // 同上
    string? _characterType; // 远端没有设置成 UTF-8 时，替它选的那个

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
        client.KeepAliveInterval = target.KeepAlive;
        using var closing = new Closing(client);

        var probe = SshShell.FindCharacterTypeAsync(client, $"{target.Credentials.Username}@{target.Host}:{target.Port}", ct); // 打开转发时就先去问
        StartForwards(client, ct);
        _characterType = await probe;
        using var agent = StartAgent(client, ct);
        (int columns, int rows) = Size();
        ShellStream shell;
        try
        {
            shell = SshShell.Open(client, (uint)columns, (uint)rows, 64 * 1024, _characterType, ReadEnvironment(environment), agent, out bool forwardsAgent);
            if (agent is not null && !forwardsAgent) ShowAgentError("服务器不允许", ct);
        }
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
                (_input, _route, _client) = (input, route, client);
                if ((columns, rows) != (_columns, _rows)) // 连接期间窗口又变了
                    input.Writer.TryWrite(s => s.ChangeWindowSize((uint)_columns, (uint)_rows, 0, 0));
            }
            var sending = Task.Factory.StartNew(() => SendLoop(shell, input.Reader), TaskCreationOptions.LongRunning);
            try
            {
                Raise(new SessionConnected(target.Host));
                if (startCommand.Trim() is { Length: > 0 } command) Write(Encoding.UTF8.GetBytes(command.ReplaceLineEndings("\r") + "\r"));
                await ReadLoopAsync(shell, ct);
            }
            finally
            {
                lock (_gate) (_input, _route, _client) = (null, null, null);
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

    /// <summary>空行和 # 开头的忽略。</summary>
    internal static IReadOnlyList<(string Name, string Value)> ReadEnvironment(string text) =>
        [.. text.Split(['\n', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line[0] != '#' && line.IndexOf('=') > 0)
            .Select(line => (line[..line.IndexOf('=')].Trim(), line[(line.IndexOf('=') + 1)..].Trim()))];

    sealed class Closing(SshClient client) : IDisposable
    {
        public void Dispose() => SshRoute.Disconnect(client);
    }

    /// <summary>另外登录一次用来传输文件。会话还没连上或已经断开时抛 <see cref="RemoteSessionException"/>。</summary>
    public Task<SshFiles> OpenFilesAsync(CancellationToken ct)
    {
        SshRoute? route;
        lock (_gate) route = _route;
        return route is null ? throw new RemoteSessionException("还没有连接") : SshFiles.OpenAsync(route, null, ct);
    }

    /// <summary>
    /// 在同一条连接上另开一个通道，找到和它同一个 sshd 进程下面、带终端的那个 shell，看它在哪个文件夹。
    /// 只有类 Unix 的服务器才行得通。
    /// </summary>
    const string FindDirectory = """
        sh -c 's=$$
        while [ "$s" -gt 1 ]; do
          set -- $(ps -o ppid= -o comm= -p "$s")
          case "$2" in *sshd*) break ;; esac
          s=$1
        done
        ps -A -o pid= -o ppid= -o tpgid= -o tty= | while read -r p pp g t; do
          [ "$pp" = "$s" ] || continue
          case "$t" in \?*|-|"") continue ;; esac
          for q in "$g" "$p"; do
            d=$(readlink "/proc/$q/cwd" 2>/dev/null || lsof -a -p "$q" -d cwd -Fn 2>/dev/null | sed -n "s/^n//p")
            case "$d" in /*) printf %s "$d"; exit ;; esac
          done
        done'
        """;

    /// <summary>命令行当前所在的文件夹；问不出来时返回 null，不抛异常。</summary>
    public async Task<string?> GetDirectoryAsync(CancellationToken ct = default)
    {
        SshClient? client;
        lock (_gate) client = _client;
        if (client is null) return null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(DirectoryTimeout);
        try
        {
            return await Task.Run(async () =>
            {
                string language = _characterType is { } type ? $"LC_CTYPE={SshFiles.Quote(type)} " : ""; // 否则 lsof 会把中文写成转义
                using var command = client.CreateCommand(language + FindDirectory.ReplaceLineEndings("\n"));
                await command.ExecuteAsync(stop.Token);
                return command.Result is ['/', ..] and var path && !path.Contains('\n') ? path : null;
            }, stop.Token);
        }
        catch (Exception) { return null; } // 服务器不允许执行命令、不是类 Unix 系统，或连接刚好断了
    }

    void Show(string text, CancellationToken ct) => _ = ReceiveAsync(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\r\n")), ct);

    void ShowAgentError(string reason, CancellationToken ct) => Show($"\e[33m代理转发没有打开：{reason}\e[0m\n", ct);

    SshAgentForwarding? StartAgent(SshClient client, CancellationToken ct)
    {
        if (!forwardAgent) return null;
        try { return SshAgentForwarding.Start(client, SshAgent.PathOf(target.Credentials.KeyFile)); }
        catch (RemoteSessionException e)
        {
            ShowAgentError(e.Message, ct);
            return null;
        }
    }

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
