using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteOne.Core.Ssh;

/// <summary>SSH 命令行，基于 SSH.NET。</summary>
public sealed class SshSession(string host, int port, Credentials credentials, ServerIdentity identity) : TerminalSession
{
    static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    readonly Lock _gate = new();
    Channel<Action<ShellStream>>? _input; // 连上之后才有；由一个任务按顺序发送
    int _columns = 80, _rows = 24;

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
        using var key = credentials.KeyFile.Length > 0
            ? SshKeyFile.Open(credentials.KeyFile, credentials.Password) ?? throw new RemoteSessionException("这个密钥需要口令")
            : null;
        using var client = await ConnectAsync(key, ct);

        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ErrorOccurred += (_, e) => failed.TrySetResult(e.Exception);
        client.KeepAliveInterval = KeepAlive;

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
                _input = input;
                if ((columns, rows) != (_columns, _rows)) // 连接期间窗口又变了
                    input.Writer.TryWrite(s => s.ChangeWindowSize((uint)_columns, (uint)_rows, 0, 0));
            }
            var sending = Task.Factory.StartNew(() => SendLoop(shell, input.Reader), TaskCreationOptions.LongRunning);
            try
            {
                Raise(new SessionConnected(host));
                await ReadLoopAsync(shell, ct);
            }
            finally
            {
                lock (_gate) _input = null;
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

    /// <summary>
    /// 连接并登录。SSH.NET 等待指纹的回答有时限，而用户可能要去核对，所以没见过的指纹先断开，确认后再连一次；
    /// 第二次给出的指纹仍要和确认过的一致。
    /// </summary>
    async Task<SshClient> ConnectAsync(PrivateKeyFile? key, CancellationToken ct)
    {
        while (true)
        {
            string? trusted = identity.FindHostKey(host, port);
            (string Type, string Fingerprint)? unknown = null;
            var client = new SshClient(new ConnectionInfo(host, port, credentials.Username, Methods(key)) { Timeout = ConnectTimeout });
            client.ConnectionInfo.AuthenticationBanner += (_, e) =>
                _ = ReceiveAsync(Encoding.UTF8.GetBytes(e.BannerMessage.ReplaceLineEndings("\r\n")), ct);
            client.HostKeyReceived += (_, e) =>
            {
                string fingerprint = "SHA256:" + e.FingerPrintSHA256;
                e.CanTrust = fingerprint == trusted;
                if (!e.CanTrust) unknown = (e.HostKeyName, fingerprint);
            };
            bool connected = false;
            try
            {
                await client.ConnectAsync(ct);
                connected = true;
                return client;
            }
            catch (Exception) when (ct.IsCancellationRequested || unknown is not null) { ct.ThrowIfCancellationRequested(); }
            catch (SshAuthenticationException e) { throw new RemoteSessionException(Explain(e, key is not null), e); }
            catch (SshOperationTimeoutException e) { throw new RemoteSessionException($"连接 {host}:{port} 超时", e) { IsNetworkFailure = true }; }
            catch (SshConnectionException e) { throw new RemoteSessionException("连接失败：" + e.Message, e) { IsNetworkFailure = true }; }
            catch (SshException e) { throw new RemoteSessionException("连接失败：" + e.Message, e); }
            finally { if (!connected) client.Dispose(); }
            await identity.ConfirmHostKeyAsync(host, port, unknown!.Value.Type, unknown.Value.Fingerprint);
        }
    }

    AuthenticationMethod[] Methods(PrivateKeyFile? key)
    {
        if (key is not null) return [new PrivateKeyAuthenticationMethod(credentials.Username, key)];
        // 不少服务器关掉了“password”，改用逐项提问的方式要密码。只回答第一个不回显的问题：
        // 之后的多半是验证码，把密码填进去没有用
        var interactive = new KeyboardInteractiveAuthenticationMethod(credentials.Username);
        bool answered = false;
        interactive.AuthenticationPrompt += (_, e) =>
        {
            foreach (var prompt in e.Prompts)
            {
                prompt.Response = "";
                if (prompt.IsEchoed || answered) continue;
                prompt.Response = credentials.Password;
                answered = true;
            }
        };
        return [new PasswordAuthenticationMethod(credentials.Username, credentials.Password), interactive];
    }

    static string Explain(SshAuthenticationException e, bool withKey) =>
        // 服务器列出的登录方式里没有我们用的那种
        e.Message.StartsWith("No suitable", StringComparison.Ordinal)
            ? withKey ? "登录失败：服务器不接受密钥登录" : "登录失败：服务器不接受密码登录，请改用密钥"
            : withKey ? "登录失败：用户名不对，或服务器上没有登记这个密钥" : "登录失败：用户名或密码不对";
}
