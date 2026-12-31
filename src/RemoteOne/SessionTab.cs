using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Rdp;
using RemoteOne.Core.Ssh;
using RemoteOne.Core.Vnc;

namespace RemoteOne;

/// <summary>
/// 一个标签页：一条连接从发起到关闭的全部状态。连接失败或中途断开时标签保留，可以用内存里的密码重连。
/// 公开成员只在界面线程上使用。
/// </summary>
/// <param name="filesTarget">画面会话传文件用的 SSH 连接，用到时才求值；没有选用时为 null。</param>
internal sealed class SessionTab(
    ConnectionProfile profile, Credentials credentials, UIHost host, IDispatcher dispatcher, CertificateTrustStore trust, SshTarget? jump = null,
    Func<SshTarget>? filesTarget = null)
{
    static readonly int[] RetrySeconds = [1, 2, 5, 10, 15, 30];

    /// <summary>连上之后稳定这么久才重新计数；两台电脑抢同一个账户时不会没完没了地互相顶掉。</summary>
    static readonly TimeSpan StableTime = TimeSpan.FromMinutes(1);

    static readonly TimeSpan OfferTimeout = TimeSpan.FromSeconds(3), NoticeTime = TimeSpan.FromSeconds(6);

    /// <summary>远端收到文件列表后要更新它自己的剪贴板，早于它粘贴会贴出原来的内容。</summary>
    static readonly TimeSpan PasteDelay = TimeSpan.FromMilliseconds(500);

    readonly State<RemoteSession?> _session = new(null);
    readonly State<FileBrowser?> _files = new(null);
    readonly State<CertificatePrompt?> _prompt = new(null);
    readonly State<string> _status = new(""), _error = new(""), _retry = new(""), _notice = new("");
    ServerIdentity? _identity;
    RdpClipboard? _rdpClipboard;
    CancellationTokenSource? _stop;
    TaskCompletionSource<bool>? _promptAnswer;
    ClipboardTextSync? _textSync;
    Timer? _retryTimer;
    int _attempt, _width, _height;
    string? _filesPath;
    bool _hasConnected, _isActive, _wantsFiles;

    public ConnectionProfile Profile => profile;
    public string Password => credentials.Password;

    /// <summary>运行中的会话；连接失败或断开后为 null，原因在 <see cref="Error"/>。</summary>
    public RemoteSession? Session => _session.Value;

    /// <summary>命令行会话的屏幕内容；其他协议为 null。</summary>
    public Terminal? Terminal { get; private set; }

    /// <summary>在界面上区分各个标签。</summary>
    internal Guid Key { get; } = Guid.NewGuid();

    /// <summary>能不能打开文件面板：SSH 会话，或选了一条 SSH 连接来传文件的画面会话。</summary>
    public bool HasFiles => profile.Protocol == RemoteProtocol.Ssh || (filesTarget is not null && !profile.ViewOnly);

    /// <summary>文件面板，没有打开时为 null。</summary>
    public FileBrowser? Files => _files.Value;

    public void ToggleFiles()
    {
        _wantsFiles = Files is null;
        if (_wantsFiles) OpenFiles();
        else CloseFiles();
    }

    /// <summary>拖到这个会话里的文件会传到哪个文件夹。</summary>
    public string UploadTarget => Files is { IsReady: true } files ? files.Path : _filesPath ?? "登录后所在的文件夹";

    /// <summary>上传拖进来的文件，面板没有打开时先打开。</summary>
    public void Upload(List<string> paths)
    {
        if (Files is null) ToggleFiles();
        Files?.Upload(paths);
    }

    void OpenFiles()
    {
        if (Files is not null || !HasFiles || Session is null) return;
        var identity = _identity!;
        var files = _files.Value = new FileBrowser(Session is SshSession ssh ? ssh.OpenFilesAsync : ct =>
        {
            var target = filesTarget!();
            return Task.Run(() => SshFiles.ConnectAsync(target, identity, ct), ct);
        }, dispatcher.Post);
        files.Open(_filesPath);
    }

    // ---------------------------------------------------------------- 拖到远程画面

    /// <summary>文件拖到画面上时的说明；<paramref name="accepts"/> 为 false 时是不能放下的原因。</summary>
    public string DropHint(out bool accepts)
    {
        accepts = false;
        if (profile.ViewOnly) return "这条连接设成了只看，不能传文件";
        if (HasFiles)
        {
            accepts = true;
            return $"松开后经 SSH 上传到 {UploadTarget}";
        }
        if (profile.Protocol == RemoteProtocol.Vnc) return "VNC 本身不能传文件。请在这条连接的“其他选项”里选一条传文件用的 SSH 连接";
        if (OperatingSystem.IsLinux()) return "Linux 上不能粘贴文件到 RDP。请在这条连接的“其他选项”里选一条传文件用的 SSH 连接";
        if (!profile.SyncClipboard || !profile.TransferFiles) return "请先在这条连接里打开“同步剪贴板”和“复制粘贴文件”，再重新连接";
        if (_rdpClipboard is null) return "系统剪贴板打不开，不能传文件";
        accepts = true;
        return "松开后点一下鼠标所在的位置，再粘贴文件";
    }

    /// <summary>传文件的进展，过几秒消失。</summary>
    public string Notice => _notice.Value;

    async void Notify(string text)
    {
        _notice.Value = text;
        await Task.Delay(NoticeTime);
        if (_notice.Value == text) _notice.Value = "";
    }

    /// <summary>经剪贴板把文件交给 RDP 远端，它收到后调用 <paramref name="paste"/>。文件会留在本机剪贴板里。</summary>
    public async void PasteFiles(List<string> paths, Action paste)
    {
        if (_rdpClipboard is not { } remote || paths.Count == 0) return;
        var session = Session;
        try
        {
            var offered = remote.WaitForFilesOffered();
            if (host.Window.Clipboard is not { } system || !await system.SetFilesAsync([.. paths.Select(p => new LocalItem(p))]))
                throw new RemoteSessionException("写不进系统剪贴板");
            await offered.WaitAsync(OfferTimeout);
            await Task.Delay(PasteDelay);
            if (Session != session || !_isActive) return; // 这几百毫秒里切走了
            paste();
            Notify("已经粘贴。没有出现的话，在远端的文件夹里再按一次 Ctrl+V");
        }
        catch (TimeoutException) { Notify("远端没有接受文件，可能禁用了剪贴板里的文件"); }
        catch (Exception e) { Notify("传不了文件：" + e.Message); } // async void：任何异常都要变成提示
    }

    /// <summary>放进剪贴板只需要位置，文件夹也一样。</summary>
    sealed class LocalItem(string path) : StorageFile
    {
        public override string Name => System.IO.Path.GetFileName(path);
        public override string Path => path;
        public override Task<Stream> OpenReadAsync() => Task.FromResult<Stream>(File.OpenRead(path));
        public override Task<Stream> OpenWriteAsync() => throw new NotSupportedException();
    }

    void CloseFiles()
    {
        if (Files is not { } files) return;
        if (files.IsReady) _filesPath = files.Path;
        files.Dispose();
        _files.Value = null;
    }

    public CertificatePrompt? Prompt => _prompt.Value;
    public string Error => _error.Value;

    /// <summary>等待自动重连时的说明，否则为空。</summary>
    public string Retry => _retry.Value;

    /// <summary>显示在标签上的状态，已连接时为空。</summary>
    public string Status => _prompt.Value is not null ? "等待确认" : _status.Value;

    /// <summary>会话正常结束（例如在远端注销），没有错误要给用户看。</summary>
    public event Action<SessionTab>? Ended;

    /// <summary>是否是当前显示的标签。VNC 只把本地剪贴板发给当前标签。</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            _isActive = value;
            _textSync?.Push();
        }
    }

    /// <summary>由用户发起的连接；正在等待自动重连时立即开始。</summary>
    public void Connect(int width, int height)
    {
        if (_stop is not null) return;
        CancelRetry();
        (_attempt, _width, _height) = (0, width, height);
        Start();
    }

    void CancelRetry()
    {
        _retryTimer?.Dispose();
        _retryTimer = null;
        _retry.Value = "";
    }

    /// <summary>只在曾经连上、又因网络原因中断时自动重连。</summary>
    bool ScheduleRetry(Exception? failure, TimeSpan connectedFor)
    {
        if (connectedFor >= StableTime) _attempt = 0;
        if (!profile.AutoReconnect || !_hasConnected || failure is not RemoteSessionException { IsNetworkFailure: true } || _attempt >= RetrySeconds.Length)
            return false;
        int seconds = RetrySeconds[_attempt++];
        _retry.Value = $"{seconds} 秒后自动重连（第 {_attempt} 次，共 {RetrySeconds.Length} 次）";
        Timer? timer = null;
        timer = _retryTimer = new Timer(_ => dispatcher.Post(() =>
        {
            if (timer is null || !ReferenceEquals(_retryTimer, timer)) return; // 已取消或已手动重连
            CancelRetry();
            Start();
        }), null, Timeout.Infinite, Timeout.Infinite);
        timer.Change(TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
        return true;
    }

    async void Start()
    {
        var stop = _stop = new CancellationTokenSource();
        RdpClipboard? rdpClipboard = null;
        bool syncClipboard = profile.SyncClipboard && !profile.ViewOnly;
        var identity = _identity = new ServerIdentity(trust, AskAsync);
        RemoteSession session;
        if (profile.Protocol == RemoteProtocol.Vnc)
        {
            session = new VncSession(profile.Host, profile.Port, credentials, syncClipboard,
                identity, profile.RequireEncryption, profile.ResizeRemote && !profile.ViewOnly);
        }
        else if (profile.Protocol == RemoteProtocol.Ssh)
        {
            session = new SshSession(new SshTarget(profile.Host, profile.Port, credentials, jump), identity, profile.Forwards);
        }
        else
        {
            if (syncClipboard) rdpClipboard = RdpClipboard.TryCreate(profile.TransferFiles);
            session = new RdpSession(profile, credentials, _width, _height, identity, rdpClipboard);
            _rdpClipboard = rdpClipboard;
        }

        var terminal = Terminal = session is TerminalSession commands ? new Terminal(commands, dispatcher) : null;
        var textSync = _textSync = session is DesktopSession { SyncsClipboardText: true } desktop ? new ClipboardTextSync(desktop, host, dispatcher, () => _isActive) : null;
        long? connectedAt = null;
        session.EventRaised += e =>
        {
            if (e is not SessionConnected) return;
            connectedAt = Environment.TickCount64;
            dispatcher.Post(() =>
            {
                _hasConnected = true;
                _status.Value = "";
                if (_wantsFiles) OpenFiles(); // 重连后照原样打开
            });
        };
        _error.Value = "";
        _status.Value = _attempt > 0 ? "正在重连…" : "正在连接…";
        _session.Value = session;

        Exception? failure = null;
        using (rdpClipboard is null ? null : new Timer(_ => dispatcher.Post(rdpClipboard.Poll), null, RdpClipboard.PollInterval, RdpClipboard.PollInterval))
        {
            try { await session.RunAsync(stop.Token); }
            catch (Exception e) { failure = e; } // async void：任何异常都要变成界面上的提示，否则进程会退出
        }
        dispatcher.Post(() =>
        {
            textSync?.Dispose();
            if (rdpClipboard is not null) _ = ReleaseAsync(rdpClipboard, host);
            AnswerPrompt(false);
            (_stop, _textSync, _rdpClipboard) = (null, null, null);
            CloseFiles();
            _session.Value = null;
            Terminal = null;
            terminal?.Dispose();
            _error.Value = failure?.Message ?? "";
            var connectedFor = connectedAt is { } since ? TimeSpan.FromMilliseconds(Environment.TickCount64 - since) : TimeSpan.Zero;
            bool retrying = !stop.IsCancellationRequested && ScheduleRetry(failure, connectedFor);
            _status.Value = retrying ? "等待重连" : failure is not null ? "已断开" : "";
            if (failure is null) Ended?.Invoke(this);
        });
    }

    public void Disconnect()
    {
        CancelRetry();
        AnswerPrompt(false);
        _stop?.Cancel();
    }

    public void AnswerPrompt(bool accept)
    {
        _prompt.Value = null;
        _promptAnswer?.TrySetResult(accept);
        _promptAnswer = null;
    }

    /// <summary>在网络线程上调用：把确认框切到界面线程，等用户回答。</summary>
    Task<bool> AskAsync(CertificatePrompt prompt)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() =>
        {
            if (_stop is null or { IsCancellationRequested: true }) { answer.SetResult(false); return; }
            _promptAnswer = answer;
            _prompt.Value = prompt;
        });
        return answer.Task;
    }

    /// <summary>macOS 后端释放时会清空它写入的内容；把从远端复制来的文字放回去，断开后还能粘贴。</summary>
    static async Task ReleaseAsync(RdpClipboard rdpClipboard, UIHost host)
    {
        var system = OperatingSystem.IsMacOS() ? host.Window.Clipboard : null;
        string? text = system is null ? null : await system.GetTextAsync();
        rdpClipboard.Dispose();
        if (text is not null && await system!.GetTextAsync() is null) await system.SetTextAsync(text);
    }
}
