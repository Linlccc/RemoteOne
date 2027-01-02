using AwAUI.Threading;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Rdp;
using RemoteOne.Core.Ssh;
using RemoteOne.Core.Vnc;

namespace RemoteOne;

public enum LivePhase
{
    /// <summary>等用户填登录信息。</summary>
    Login,
    Connecting,
    /// <summary>等用户核对身份，或回答服务器的问题。</summary>
    Asking,
    Live,
    /// <summary>断开了，正等着自动重连。</summary>
    Waiting,
    Ended,
}

/// <summary>
/// 一次进行中的使用：用某种方式进入某台设备，从填登录信息、连接，到断开后重连的全部状态。
/// 公开成员只在界面线程上使用。
/// </summary>
public sealed partial class LiveSession(Workspace workspace, Device device, Way way, UIHost initialHost, IDispatcher dispatcher, Func<(int Width, int Height)> size)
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

    readonly State<Device> _device = new(device);
    readonly State<RemoteSession?> _session = new(null);
    readonly State<FileBrowser?> _files = new(null);
    readonly State<bool> _isReady = new(false);
    readonly State<LoginForm?> _form = new(null);
    readonly State<CertificatePrompt?> _prompt = new(null);
    readonly State<LoginQuestions?> _questions = new(null);
    readonly State<string> _error = new(""), _retry = new(""), _notice = new("");
    readonly State<string?> _directory = new(null), _pendingText = new(null);
    TaskCompletionSource<string[]?>? _questionAnswer;
    TaskCompletionSource<bool>? _promptAnswer;
    RdpClipboard? _rdpClipboard;
    CancellationTokenSource? _stop;
    ClipboardTextSync? _textSync;
    Timer? _retryTimer;
    Login? _login;
    int _attempt;
    bool _hasConnected, _isActive;

    /// <summary>在界面上区分各个会话。</summary>
    internal Guid Key { get; } = Guid.NewGuid();

    public Device Device => _device.Value;
    public Way Way => way;
    public string Title => Device.DisplayName;

    /// <summary>已经登录用的；还没有填时为 null。</summary>
    internal Credentials? Credentials => _login?.Credentials;

    public bool IsViewOnly => (Device[way] as ScreenWay)?.ViewOnly == true;

    /// <summary>画面按原始大小显示，不缩放。</summary>
    internal State<bool> ActualSize { get; } = new((device[way] as ScreenWay)?.ActualSize == true);

    /// <summary>会话所在的窗口。</summary>
    public UIHost Host
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            if (_textSync is null || Session is not DesktopSession desktop) return;
            _textSync.Dispose();
            _textSync = new(desktop, value, dispatcher, () => _isActive, connected: Phase == LivePhase.Live);
        }
    } = initialHost;

    /// <summary>正在显示它的画面或命令行，由界面设置。</summary>
    internal RemoteScreen? Screen { get; set; }
    internal TerminalScreen? CommandLine { get; set; }

    /// <summary>让键盘输入回到远端。</summary>
    internal void FocusRemote()
    {
        if (Phase != LivePhase.Live) return;
        if (Terminal is not null) CommandLine?.Focus();
        else Screen?.Focus();
    }

    /// <summary>正在运行的会话；文件、连接失败或断开后为 null。</summary>
    public RemoteSession? Session => _session.Value;

    /// <summary>命令行的屏幕内容；其他方式为 null。</summary>
    public Terminal? Terminal { get; private set; }

    /// <summary>文件会话的内容；其他方式为 null。</summary>
    public FileBrowser? Files => _files.Value;

    public LoginForm? Form => _form.Value;
    public CertificatePrompt? Prompt => _prompt.Value;

    /// <summary>服务器在登录时提的问题，例如验证码；没有时为 null。</summary>
    public LoginQuestions? Questions => _questions.Value;

    /// <summary>填写中的回答，和问题一一对应。</summary>
    internal List<State<string>> Answers { get; private set; } = [];

    /// <summary>为什么断开了。</summary>
    public string Error => _error.Value;

    /// <summary>等待自动重连时的说明，否则为空。</summary>
    public string Retry => _retry.Value;

    public LivePhase Phase =>
        _form.Value is not null ? LivePhase.Login
        : _prompt.Value is not null || _questions.Value is not null ? LivePhase.Asking
        : _isReady.Value ? LivePhase.Live
        : _session.Value is not null || _files.Value is not null ? LivePhase.Connecting
        : _retry.Value.Length > 0 ? LivePhase.Waiting : LivePhase.Ended;

    /// <summary>会话正常结束（例如在远端注销），没有错误要给用户看。</summary>
    public event Action<LiveSession>? Ended;

    /// <summary>键盘对着的是不是它。VNC 只把本地剪贴板发给当前的会话。</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            _isActive = value;
            _textSync?.Push();
        }
    }

    // ---------------------------------------------------------------- 连接

    /// <summary>由用户发起的连接；正在等待自动重连时立即开始。</summary>
    public void Connect() => Connect(null);

    void Connect(LoginForm? typed)
    {
        if (_stop is not null) return;
        CancelRetry();
        _attempt = 0;
        _error.Value = "";
        _device.Value = workspace.Library.Find(Device.Id) ?? Device; // 断开期间可能改过设置
        ActualSize.Value = (Device[way] as ScreenWay)?.ActualSize == true;
        try { _login = workspace.Prepare(Device, way, typed); }
        catch (LoginNeededException e)
        {
            _form.Value = e.Form;
            return;
        }
        catch (Exception e) // 密钥文件读不了、要经由的设备有问题等
        {
            (_form.Value, _error.Value) = (null, e.Message);
            return;
        }
        _form.Value = null;
        Start();
    }

    /// <summary>改动填写中的内容。</summary>
    internal void Fill(Func<LoginForm, LoginForm> change)
    {
        if (_form.Value is { } form) _form.Value = change(form);
    }

    internal void SubmitForm()
    {
        if (_form.Value is { } form) Connect(form);
    }

    /// <summary>不用保存的登录方式，重新填一次。</summary>
    internal void AskLogin(string error = "")
    {
        CancelRetry();
        var used = _login?.Credentials;
        bool isSsh = way is Way.Shell or Way.Files;
        _form.Value = new(used?.Username ?? "", used?.Domain ?? "", KeyFile: used?.KeyFile ?? "", UsesKey: isSsh && used?.KeyFile.Length > 0, Error: error);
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
        if (!Device.AutoReconnect || !_hasConnected || failure is not RemoteSessionException { IsNetworkFailure: true } || _attempt >= RetrySeconds.Length)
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

    ServerIdentity NewIdentity(SshTarget? gateway) =>
        new(workspace.Trust, AskAsync, gateway is null ? "" : CertificateTrustStore.Endpoint(gateway.Host, gateway.Port)) { Ask = AskQuestionsAsync };

    void Start()
    {
        if (way == Way.Files) StartFiles();
        else StartSession();
    }

    void OnConnected()
    {
        _hasConnected = true;
        _isReady.Value = true;
        _login?.Connected?.Invoke();
        if (_login is not null) _login = _login with { Connected = null }; // 重连时不用再存
        workspace.Change(Device.Id, d => d with { LastUsed = DateTimeOffset.Now, LastWay = way });
    }

    /// <summary>连接结束后的收尾。</summary>
    void Finish(Exception? failure, TimeSpan connectedFor, bool stopped)
    {
        AnswerPrompt(false);
        AnswerQuestions(null);
        (_stop, _isReady.Value) = (null, false);
        _error.Value = failure?.Message ?? "";
        if (stopped) return;
        if (failure is RemoteSessionException { RejectedBy: { } host } && host == Device.Address) AskLogin(_login?.Credentials is { Password.Length: 0, KeyFile.Length: 0 } ? "" : failure.Message); // 当场就能改，不用先看一遍错误；什么都没填过时不算错
        else if (!ScheduleRetry(failure, connectedFor) && failure is null) Ended?.Invoke(this);
    }

    // ---------------------------------------------------------------- 文件

    void StartFiles()
    {
        var stop = _stop = new CancellationTokenSource();
        var (target, identity) = (Workspace.TargetOf(Device, _login!.Credentials, _login.Via), NewIdentity(null));
        // 命令行已经登录着时借它的连接，不用再登录一次
        var shell = workspace.Live.FirstOrDefault(s => s.Device.Id == Device.Id && s is { Session: SshSession, Phase: LivePhase.Live })?.Session as SshSession;
        var browser = new FileBrowser(shell is null ? ct => Task.Run(() => SshFiles.ConnectAsync(target, identity, ct), ct) : shell.OpenFilesAsync, dispatcher.Post);
        long connectedAt = 0;
        browser.Opened += failure =>
        {
            if (_files.Value != browser) return;
            if (failure is null)
            {
                connectedAt = Environment.TickCount64;
                OnConnected();
                return;
            }
            RememberFolder();
            _files.Value = null;
            browser.Dispose();
            Finish(failure, connectedAt == 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Environment.TickCount64 - connectedAt), stop.IsCancellationRequested);
        };
        _files.Value = browser;
        browser.Open(Device.FilesPath);
    }

    /// <summary>下次打开时回到这个文件夹。</summary>
    void RememberFolder()
    {
        if (Files is { IsReady: true } files) workspace.Change(Device.Id, d => d with { FilesPath = files.Path });
    }

    // ---------------------------------------------------------------- 画面和命令行

    async void StartSession()
    {
        var stop = _stop = new CancellationTokenSource();
        var (credentials, via) = (_login!.Credentials, _login.Via);
        var identity = NewIdentity(way == Way.Shell ? null : via);
        var gateway = way == Way.Shell || via is null ? null : new SshGateway(via, identity);
        var (width, height) = size();
        RdpClipboard? rdpClipboard = null;
        TerminalLog? log = null;
        RemoteSession session;
        if (way == Way.Vnc)
        {
            var vnc = Device.Vnc!;
            session = new VncSession(Device.Address, vnc.Port, credentials, vnc.SyncClipboard && !vnc.ViewOnly, identity, vnc.RequireEncryption, vnc.ResizeRemote && !vnc.ViewOnly,
                vnc.FewerColors, vnc.FewerColors && vnc.Quality == PictureQuality.Auto ? PictureQuality.Fast : vnc.Quality, vnc.IsExclusive) { Gateway = gateway };
        }
        else if (way == Way.Shell)
        {
            var ssh = Device.Ssh!;
            log = ssh.LogFolder.Length > 0 ? new(ssh.LogFolder, Title) : null;
            session = new SshSession(Workspace.TargetOf(Device, credentials, via), identity, ssh.Forwards, ssh.ForwardAgent, ssh.Environment, ssh.StartCommand) { Log = log };
        }
        else
        {
            var rdp = Device.Rdp!;
            if (rdp is { SyncClipboard: true, ViewOnly: false }) rdpClipboard = RdpClipboard.TryCreate(rdp.TransferFiles);
            session = new RdpSession(Device.Address, rdp, credentials, width, height, identity, rdpClipboard) { Gateway = gateway };
            _rdpClipboard = rdpClipboard;
        }

        var terminal = Terminal = session is TerminalSession commands ? new Terminal(commands, dispatcher, workspace.Preferences.Terminal) : null;
        _textSync = session is DesktopSession { SyncsClipboardText: true } desktop ? new ClipboardTextSync(desktop, Host, dispatcher, () => _isActive) : null;
        long? connectedAt = null;
        session.EventRaised += e =>
        {
            if (e is not SessionConnected connected) return;
            connectedAt = Environment.TickCount64;
            dispatcher.Post(() =>
            {
                OnConnected();
                if (session is VncSession { IgnoresExclusive: true }) Notify("Mac 不支持独占，其他人可能还连着这台电脑");
                if (connected.IsSilent) Notify("还没有答复麦克风权限，这次连接没有声音；答复后重新连接就有", NoticeTime * 2);
            });
        };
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
            (_textSync, _rdpClipboard) = (null, null);
            if (!stop.IsCancellationRequested) KeepPicture(); // 用户自己断开的，那时已经留过了
            _session.Value = null;
            Terminal = null;
            terminal?.Dispose();
            Finish(failure, connectedAt is { } since ? TimeSpan.FromMilliseconds(Environment.TickCount64 - since) : TimeSpan.Zero, stop.IsCancellationRequested);
        });
    }

    /// <summary>留下最后看到的画面，显示在设备卡片上。</summary>
    void KeepPicture()
    {
        if (workspace.Preferences.KeepsPictures && Session is DesktopSession desktop && workspace.Library.Find(Device.Id) is not null) workspace.Pictures.Save(Device.Id, desktop.Framebuffer);
    }

    public void Disconnect()
    {
        if (_isReady.Value) KeepPicture();
        CancelRetry();
        AnswerPrompt(false);
        AnswerQuestions(null);
        _stop?.Cancel();
        if (Files is not { } files) return;
        RememberFolder();
        files.Dispose();
        (_files.Value, _isReady.Value, _stop) = (null, false, null);
    }

    // ---------------------------------------------------------------- 核对身份、回答问题

    internal static string PromptTitle(CertificatePrompt prompt) => (prompt.Kind, prompt.Changed) switch
    {
        (IdentityKind.SshKey or IdentityKind.MacKey, true) => "它的指纹变了",
        (IdentityKind.SshKey or IdentityKind.MacKey, false) => "第一次见到它",
        (IdentityKind.MacWithoutEncryption, _) => "这次连接没有加密",
        (_, true) => "它的证书变了",
        _ => "还不能确认它是谁",
    };

    internal static string PromptText(CertificatePrompt prompt) => (prompt.Kind, prompt.Changed) switch
    {
        (IdentityKind.SshKey, true) => "和你上次信任的不同。可能是对方重装了系统，也可能有人在冒充它。确认之前不会登录。",
        (IdentityKind.SshKey, false) => "和服务器上的指纹核对一下，一致再继续。以后指纹变化会再次提醒。",
        (IdentityKind.MacKey, true) => "和你上次信任的不同。可能是对方重装了系统，或者这个地址换了一台 Mac，也可能有人在冒充它。确认之前不会发送密码。",
        (IdentityKind.MacKey, false) => "最好在可信的网络里做第一次连接。以后指纹变化会再次提醒。",
        (IdentityKind.MacWithoutEncryption, _) => "以前这里是一台会加密的 Mac，这次对方没有提供加密。可能是这个地址换了一台电脑，也可能有人在冒充它。继续的话，画面和按键都可能被同一网络里的人看到。",
        (_, true) => "和你上次信任的不同。可能是对方重装系统或证书到期更换，也可能有人在冒充它。确认之前不会发送密码。",
        _ => "它用的是自签名证书，第一次连接 Windows 时很常见。确认之前不会发送密码。",
    };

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

    /// <summary>macOS 后端释放时会清空它写入的内容；把从远端复制来的文字放回去，断开后还能粘贴。</summary>
    static async Task ReleaseAsync(RdpClipboard rdpClipboard, UIHost host)
    {
        var system = OperatingSystem.IsMacOS() ? host.Window.Clipboard : null;
        string? text = system is null ? null : await system.GetTextAsync();
        rdpClipboard.Dispose();
        if (text is not null && await system!.GetTextAsync() is null) await system.SetTextAsync(text);
    }
}
