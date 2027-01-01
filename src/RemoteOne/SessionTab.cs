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
public sealed class SessionTab(
    ConnectionProfile profile, Credentials credentials, UIHost initialHost, IDispatcher dispatcher, CertificateTrustStore trust, SshTarget? jump = null,
    Func<SshTarget>? filesTarget = null, Func<TerminalLook>? terminalSettings = null)
{
    static readonly int[] RetrySeconds = [1, 2, 5, 10, 15, 30];

    /// <summary>连上之后稳定这么久才重新计数；两台电脑抢同一个账户时不会没完没了地互相顶掉。</summary>
    static readonly TimeSpan StableTime = TimeSpan.FromMinutes(1);

    /// <summary>远端这么久没有再来取，就当作它不取了。</summary>
    static readonly TimeSpan PasteIdle = TimeSpan.FromSeconds(30);

    /// <summary>取完之后再等等：远端可能还会回头读一遍，这时换掉剪贴板会让它粘贴失败。</summary>
    static readonly TimeSpan RestoreDelay = TimeSpan.FromSeconds(3);

    static readonly TimeSpan OfferTimeout = TimeSpan.FromSeconds(3), NoticeTime = TimeSpan.FromSeconds(6);

    /// <summary>远端收到文件列表后要更新它自己的剪贴板，早于它粘贴会贴出原来的内容。</summary>
    static readonly TimeSpan PasteDelay = TimeSpan.FromMilliseconds(500);

    readonly State<RemoteSession?> _session = new(null);
    readonly State<FileBrowser?> _files = new(null);
    readonly State<CertificatePrompt?> _prompt = new(null);
    readonly State<LoginQuestions?> _questions = new(null);
    TaskCompletionSource<string[]?>? _questionAnswer;
    readonly State<string> _status = new(""), _error = new(""), _retry = new(""), _notice = new("");
    readonly State<string?> _directory = new(null), _pendingText = new(null);
    ServerIdentity? _identity;
    RdpClipboard? _rdpClipboard;
    CancellationTokenSource? _stop;
    TaskCompletionSource<bool>? _promptAnswer;
    ClipboardTextSync? _textSync;
    Timer? _retryTimer;
    int _attempt, _width, _height;
    string? _filesPath;
    bool _hasConnected, _isActive, _wantsFiles;

    /// <summary>标签所在的窗口。</summary>
    public UIHost Host
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            if (_textSync is null || Session is not DesktopSession desktop) return;
            _textSync.Dispose();
            _textSync = new(desktop, value, dispatcher, () => _isActive, connected: Status.Length == 0);
        }
    } = initialHost;

    /// <summary>正在显示它的画面或命令行，由界面设置。</summary>
    internal RemoteScreen? Screen { get; set; }
    internal TerminalScreen? CommandLine { get; set; }

    /// <summary>让键盘输入回到远端。</summary>
    internal void FocusRemote()
    {
        if (Terminal is not null) CommandLine?.Focus();
        else Screen?.Focus();
    }

    public ConnectionProfile Profile => profile;

    /// <summary>用同样的登录方式再开一个。</summary>
    internal SessionTab Duplicate() => new(profile, credentials, Host, dispatcher, trust, jump, filesTarget, terminalSettings);

    /// <summary>画面按原始大小显示，不缩放。</summary>
    internal State<bool> ActualSize { get; } = new(profile.ActualSize);

    /// <summary>显示帧率、流量和延迟。</summary>
    internal State<bool> ShowsInfo { get; } = new(false);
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
    public string UploadTarget => _directory.Value ?? (Files is { IsReady: true } files ? files.Path : _filesPath ?? "登录后所在的文件夹");

    /// <summary>把拖进来的文件交给文件面板，没有打开时先打开。</summary>
    void ToFiles(Action<FileBrowser, string?> place, string? directory)
    {
        if (Files is null)
        {
            _filesPath = directory ?? _filesPath;
            ToggleFiles();
        }
        if (Files is { } files) place(files, directory);
    }

    // ---------------------------------------------------------------- 拖到命令行

    Task<string?>? _asking;

    /// <summary>开始拖到命令行上时问一次它当前在哪个文件夹；同一次拖动不重复问。</summary>
    Task<string?> AskDirectory()
    {
        return _asking ??= Ask();

        async Task<string?> Ask() => Session is SshSession ssh ? _directory.Value = await ssh.GetDirectoryAsync() : null;
    }

    public void ForgetDirectory() => (_asking, _directory.Value) = (null, null);

    bool DragsOwnFiles => Files is not null && RemoteDrag.Current?.Browser == Files;

    /// <summary>拖到命令行上时的说明；不能放下时为 null。</summary>
    public string? CommandHint(DragEvent e)
    {
        if (Status.Length > 0 || Terminal is null) return null;
        if (DragsOwnFiles) return "松开后填入路径";
        if (Dragged.Text(e.Data) is not null) return "松开后粘贴到命令行";
        if (!HasFiles || !Dragged.HasFiles(e.Data)) return null;
        _ = AskDirectory();
        return $"把{Dragged.Describe(e.Data)}{(RemoteDrag.Current is null ? "上传到" : "复制到")} {UploadTarget}";
    }

    public async void DropOnCommand(DragEvent e)
    {
        if (CommandHint(e) is null) return;
        if (DragsOwnFiles) CommandLine?.Paste(string.Join(' ', RemoteDrag.Current!.Files.Select(f => SshFiles.Quote(f.Path))) + " ");
        else if (Dragged.Text(e.Data) is { } text) PasteText(text);
        else
        {
            var place = FileBrowser.Capture(e);
            string? directory = await AskDirectory(); // 不抛异常
            ForgetDirectory();
            if (Session is not null) ToFiles(place, directory);
        }
        CommandLine?.Focus();
    }

    /// <summary>文件能不能直接放到标签上。</summary>
    public bool AcceptsOnTab(DragEvent e) => Status.Length == 0 && Session is not null && HasFiles && Dragged.HasFiles(e.Data) && !DragsOwnFiles;

    public void DropOnTab(DragEvent e)
    {
        if (Terminal is not null) DropOnCommand(e);
        else ToFiles(FileBrowser.Capture(e), null);
    }

    /// <summary>等用户确认的多行文字；没有时为 null。</summary>
    public string? PendingText => _pendingText.Value;

    /// <summary>多行的粘贴进去可能立刻逐行执行，先让用户看一眼。</summary>
    void PasteText(string text)
    {
        // 控制字符会被当成按键，例如 Esc
        text = string.Concat(text.ReplaceLineEndings("\n").Where(c => c is '\n' or '\t' || !char.IsControl(c))).TrimEnd('\n');
        if (text.Contains('\n')) _pendingText.Value = text;
        else if (text.Length > 0) CommandLine?.Paste(text);
    }

    public void AnswerPaste(bool accept)
    {
        string? text = _pendingText.Value;
        _pendingText.Value = null;
        if (accept && text is not null) CommandLine?.Paste(text);
        CommandLine?.Focus();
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

    /// <summary>文件拖到画面上时的说明，没有文件时为 null；<paramref name="accepts"/> 为 false 时是不能放下的原因。</summary>
    public string? ScreenHint(DragEvent e, out bool accepts)
    {
        accepts = false;
        if (Status.Length > 0 || !Dragged.HasFiles(e.Data)) return null;
        if (profile.ViewOnly) return "这条连接设成了只看，不能传文件";
        if (HasFiles)
        {
            accepts = !DragsOwnFiles;
            return accepts ? $"把{Dragged.Describe(e.Data)}经 SSH {(RemoteDrag.Current is null ? "上传到" : "复制到")} {UploadTarget}" : null;
        }
        if (profile.Protocol == RemoteProtocol.Vnc) return "VNC 本身不能传文件。请在这条连接的“本机资源”里选一条传文件用的 SSH 连接";
        if (OperatingSystem.IsLinux()) return "Linux 上不能粘贴文件到 RDP。请在这条连接的“本机资源”里选一条传文件用的 SSH 连接";
        if (!profile.SyncClipboard || !profile.TransferFiles) return "请先在这条连接里打开“同步剪贴板”和“复制粘贴文件”，再重新连接";
        if (_rdpClipboard is null) return "系统剪贴板打不开，不能传文件";
        accepts = true;
        return $"松开后点一下鼠标所在的位置，再粘贴{Dragged.Describe(e.Data)}";
    }

    public async void DropOnScreen(DragEvent e)
    {
        ScreenHint(e, out bool accepts);
        if (!accepts) return;
        if (HasFiles) { ToFiles(FileBrowser.Capture(e), null); return; }
        var position = e.Position;
        void Paste() => Screen?.PasteAt(position);
        if (RemoteDrag.Current is { } drag)
        {
            Notify($"正在从服务器取回{Dragged.Describe(e.Data)}…", NoticeTime * 100);
            if (await drag.Browser.DownloadTemporary(drag.Files) is { } fetched) PasteFiles(fetched, Paste);
            else Notify("取回文件失败，原因见那台服务器的传输列表");
        }
        else if (FileBrowser.LocalPaths(e.Data) is { Count: > 0 } paths) PasteFiles(paths, Paste);
        else
        {
            try { PasteFiles(await PromisedFiles.ReceiveAsync(), Paste); }
            catch (Exception error) { Notify("收不到拖进来的文件：" + error.Message); }
        }
    }

    /// <summary>传文件的进展，过几秒消失。</summary>
    public string Notice => _notice.Value;

    internal async void Notify(string text, TimeSpan? time = null)
    {
        _notice.Value = text;
        await Task.Delay(time ?? NoticeTime);
        if (_notice.Value == text) _notice.Value = "";
    }

    const int MaxTyped = 10_000, TypedAtOnce = 20;
    static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(15);

    /// <summary>把本机剪贴板里的文字一个个敲给远端，用在登录界面等不能粘贴的地方。分批发，远端的程序才跟得上。</summary>
    internal async void TypeClipboard()
    {
        if (Session is not DesktopSession session || profile.ViewOnly || Host.Window.Clipboard is not { } clipboard) return;
        try
        {
            string text = (await clipboard.GetTextAsync() ?? "").ReplaceLineEndings("\n");
            Screen?.Focus();
            if (text.Length == 0) { Notify("剪贴板里没有文字"); return; }
            if (text.Length > MaxTyped) { Notify($"文字太长，最多能输入 {MaxTyped} 个字"); return; }
            int count = 0;
            foreach (var character in text.EnumerateRunes())
            {
                if (Session != session) return;
                if (character.Value is not ('\n' or '\t') && System.Text.Rune.IsControl(character)) continue;
                session.SendCharacter(character);
                if (++count % TypedAtOnce == 0) await Task.Delay(TypingPause);
            }
        }
        catch (Exception e) { Notify("读不到剪贴板：" + e.Message); }
    }

    int _pasting;

    /// <summary>
    /// 经剪贴板把文件交给 RDP 远端，它收到后调用 <paramref name="paste"/>。
    /// 远端取完之后，本机剪贴板恢复成原来的内容。
    /// </summary>
    public async void PasteFiles(List<string> paths, Action paste)
    {
        if (_rdpClipboard is not { } remote || paths.Count == 0) return;
        var session = Session;
        int number = ++_pasting;
        try
        {
            var before = await ClipboardSnapshot.TakeAsync(Host.Window.Clipboard);
            var (total, count) = await Task.Run(() => Measure(paths));
            var offered = remote.WaitForFilesOffered();
            if (Host.Window.Clipboard is not { } system || !await system.SetFilesAsync([.. paths.Select(p => new LocalItem(p))]))
                throw new RemoteSessionException("写不进系统剪贴板");
            var ours = await ClipboardSnapshot.TakeAsync(system);
            await offered.WaitAsync(OfferTimeout);
            await Task.Delay(PasteDelay);
            if (Session != session || !_isActive) return; // 这几百毫秒里切走了
            long start = remote.BytesServed, last = 0, needed = total - 8L * count; // 恰好 8 字节的内容不会计入，见 BytesServed
            paste();
            Notify("已经粘贴。没有出现的话，在远端的文件夹里再按一次 Ctrl+V");
            for (long changed = Environment.TickCount64; ;)
            {
                await Task.Delay(200);
                if (Session != session || number != _pasting) return;
                long served = remote.BytesServed - start, idle = Environment.TickCount64 - changed;
                if (served != last)
                {
                    (last, changed) = (served, Environment.TickCount64);
                    if (served < needed) Notify($"正在传给远端：{FileBrowser.SizeText(served)} / {FileBrowser.SizeText(total)}");
                    else Notify(count == 1 ? "远端已经取走文件" : $"远端已经取走 {count} 个文件");
                }
                else if (idle > PasteIdle.TotalMilliseconds) return; // 没有粘贴，或在远端跳过了一些；剪贴板留着，还能再粘贴
                else if (last > 0 && served >= needed && idle > RestoreDelay.TotalMilliseconds) break;
            }
            if (before is not null && ours is not null) await before.RestoreAsync(system, ours);
        }
        catch (TimeoutException) { Notify("远端没有接受文件，可能禁用了剪贴板里的文件"); }
        catch (Exception e) { Notify("传不了文件：" + e.Message); } // async void：任何异常都要变成提示
    }

    static (long Bytes, int Files) Measure(List<string> paths)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true };
        return (paths.Sum(SshFiles.LocalSize), paths.Sum(p => Directory.Exists(p) ? Directory.EnumerateFiles(p, "*", options).Count() : 1));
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
    public string Status => _prompt.Value is not null ? "等待确认" : _questions.Value is not null ? "等待填写" : _status.Value;

    /// <summary>正在连接，还没有画面可以看，也不需要用户做什么。</summary>
    public bool IsConnecting => Session is not null && _prompt.Value is null && _questions.Value is null && _status.Value.Length > 0;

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
        bool tunneled = jump is not null && profile.Protocol != RemoteProtocol.Ssh;
        var identity = _identity = new ServerIdentity(trust, AskAsync, tunneled ? CertificateTrustStore.Endpoint(jump!.Host, jump.Port) : "") { Ask = AskQuestionsAsync };
        var gateway = tunneled ? new SshGateway(jump!, identity) : null;
        TerminalLog? log = null;
        RemoteSession session;
        if (profile.Protocol == RemoteProtocol.Vnc)
        {
            session = new VncSession(profile.Host, profile.Port, credentials, syncClipboard,
                identity, profile.RequireEncryption, profile.ResizeRemote && !profile.ViewOnly, profile.PreferSmoothness,
                profile.PreferSmoothness && profile.Quality == PictureQuality.Auto ? PictureQuality.Fast : profile.Quality, profile.IsExclusive) { Gateway = gateway };
        }
        else if (profile.Protocol == RemoteProtocol.Ssh)
        {
            log = profile.LogFolder.Length > 0 ? new(profile.LogFolder, profile.DisplayName) : null;
            session = new SshSession(TargetOf(profile, credentials, jump), identity, profile.Forwards, profile.ForwardAgent, profile.Environment, profile.StartCommand) { Log = log };
        }
        else
        {
            if (syncClipboard) rdpClipboard = RdpClipboard.TryCreate(profile.TransferFiles);
            session = new RdpSession(profile, credentials, _width, _height, identity, rdpClipboard) { Gateway = gateway };
            _rdpClipboard = rdpClipboard;
        }

        var terminal = Terminal = session is TerminalSession commands ? new Terminal(commands, dispatcher, terminalSettings?.Invoke()) : null;
        _textSync = session is DesktopSession { SyncsClipboardText: true } desktop ? new ClipboardTextSync(desktop, Host, dispatcher, () => _isActive) : null;
        long? connectedAt = null;
        session.EventRaised += e =>
        {
            if (e is not SessionConnected connected) return;
            connectedAt = Environment.TickCount64;
            dispatcher.Post(() =>
            {
                _hasConnected = true;
                _status.Value = "";
                if (_wantsFiles) OpenFiles(); // 重连后照原样打开
                if (session is VncSession { IgnoresExclusive: true }) Notify("Mac 不支持独占，其他人可能还连着这台电脑");
                if (connected.IsSilent) Notify("还没有答复麦克风权限，这次连接没有声音；答复后重新连接就有", NoticeTime * 2);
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
        string? logError = log?.Error;
        log?.Dispose();
        if (logError is not null && failure is null) failure = new RemoteSessionException("会话已经结束，但没能记录下来：" + logError);
        dispatcher.Post(() =>
        {
            _textSync?.Dispose();
            _pendingText.Value = null;
            ForgetDirectory();
            if (rdpClipboard is not null) _ = ReleaseAsync(rdpClipboard, Host);
            AnswerPrompt(false);
            AnswerQuestions(null);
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
        AnswerQuestions(null);
        _stop?.Cancel();
    }

    internal static string PromptTitle(CertificatePrompt prompt) => (prompt.Kind, prompt.Changed) switch
    {
        (IdentityKind.SshKey, true) => "服务器的指纹变了",
        (IdentityKind.SshKey, false) => "第一次连接这台服务器",
        (IdentityKind.MacKey, true) => "这台 Mac 的指纹变了",
        (IdentityKind.MacKey, false) => "第一次加密连接这台 Mac",
        (IdentityKind.MacWithoutEncryption, _) => "这次连接没有加密",
        (_, true) => "服务器证书变了",
        _ => "无法验证服务器身份",
    };

    internal static string PromptText(CertificatePrompt prompt) => (prompt.Kind, prompt.Changed) switch
    {
        (IdentityKind.SshKey, true) => "这台服务器的指纹和你上次信任的不同。可能是对方重装了系统，也可能有人在冒充它。确认之前不会登录。",
        (IdentityKind.SshKey, false) => "请和服务器上的指纹核对，一致再继续。确认之前不会登录，以后指纹变化会再次提醒。",
        (IdentityKind.MacKey, true) => "这台 Mac 的指纹和你上次信任的不同。可能是对方重装了系统，或者这个地址换了一台 Mac，也可能有人在冒充它。确认之前不会发送密码。",
        (IdentityKind.MacKey, false) => "最好在可信的网络里做第一次连接。确认后会记住这个指纹，以后变化会再次提醒。确认之前不会发送密码。",
        (IdentityKind.MacWithoutEncryption, _) => "以前这里是一台会加密的 Mac，这次对方没有提供加密。可能是这个地址换了一台电脑，也可能有人在冒充它。继续的话，画面和按键都可能被同一网络里的人看到。",
        (_, true) => "这台服务器的证书和你上次信任的不同。可能是对方重装系统或证书到期更换，也可能有人在冒充它。确认之前不会发送密码。",
        _ => "这台服务器用的是自签名证书，第一次连接 Windows 电脑时很常见。确认之前不会发送密码。",
    };

    public void AnswerPrompt(bool accept)
    {
        _prompt.Value = null;
        _promptAnswer?.TrySetResult(accept);
        _promptAnswer = null;
    }

    /// <summary>服务器在登录时提的问题，例如验证码；没有时为 null。</summary>
    public LoginQuestions? Questions => _questions.Value;

    /// <summary>填写中的回答，和问题一一对应。</summary>
    internal List<State<string>> Answers { get; private set; } = [];

    /// <param name="answers">null 表示用户取消。</param>
    public void AnswerQuestions(string[]? answers)
    {
        _questions.Value = null;
        Answers = [];
        _questionAnswer?.TrySetResult(answers);
        _questionAnswer = null;
    }

    internal Task<string[]?> AskQuestionsAsync(LoginQuestions questions)
    {
        var answer = new TaskCompletionSource<string[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.Post(() =>
        {
            if (_stop is null or { IsCancellationRequested: true }) { answer.SetResult(null); return; }
            _questionAnswer?.TrySetResult(null); // 上一组没有回答就超时了
            _questionAnswer = answer;
            Answers = [.. questions.Questions.Select(_ => new State<string>(""))];
            _questions.Value = questions;
        });
        return answer.Task;
    }

    /// <summary>按连接里的设置登录这台 SSH 服务器。</summary>
    internal static SshTarget TargetOf(ConnectionProfile profile, Credentials credentials, SshTarget? jump)
    {
        var target = new SshTarget(profile.Host, profile.Port, credentials, jump)
        {
            Compress = profile.Compress,
            Proxy = profile.Proxy == ProxyKind.None ? null : new(profile.Proxy, profile.ProxyHost, profile.ProxyPort),
        };
        return profile.KeepAliveSeconds > 0 ? target with { KeepAlive = TimeSpan.FromSeconds(profile.KeepAliveSeconds) } : target;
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
