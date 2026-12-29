using AwAUI.Threading;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Rdp;
using RemoteOne.Core.Vnc;

namespace RemoteOne;

/// <summary>
/// 一个标签页：一条连接从发起到关闭的全部状态。连接失败或中途断开时标签保留，可以用内存里的密码重连。
/// 公开成员只在界面线程上使用。
/// </summary>
internal sealed class SessionTab(
    ConnectionProfile profile, Credentials credentials, UIHost host, IDispatcher dispatcher, CertificateTrustStore trust)
{
    readonly State<RemoteSession?> _session = new(null);
    readonly State<CertificatePrompt?> _prompt = new(null);
    readonly State<string> _status = new(""), _error = new("");
    CancellationTokenSource? _stop;
    TaskCompletionSource<bool>? _promptAnswer;
    ClipboardTextSync? _textSync;
    bool _isActive;

    public ConnectionProfile Profile => profile;
    public string Password => credentials.Password;

    /// <summary>运行中的会话；连接失败或断开后为 null，原因在 <see cref="Error"/>。</summary>
    public RemoteSession? Session => _session.Value;
    public CertificatePrompt? Prompt => _prompt.Value;
    public string Error => _error.Value;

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

    public async void Connect(int width, int height)
    {
        if (_stop is not null) return;
        var stop = _stop = new CancellationTokenSource();
        RdpClipboard? rdpClipboard = null;
        RemoteSession session;
        if (profile.Protocol == RemoteProtocol.Vnc)
        {
            session = new VncSession(profile.Host, profile.Port, credentials, profile.SyncClipboard);
        }
        else
        {
            if (profile.SyncClipboard) rdpClipboard = RdpClipboard.TryCreate();
            session = new RdpSession(profile.Host, profile.Port, credentials, width, height, trust, AskAsync, profile.PlayAudio, rdpClipboard);
        }

        var textSync = _textSync = session.SyncsClipboardText ? new ClipboardTextSync(session, host, dispatcher, () => _isActive) : null;
        session.EventRaised += e =>
        {
            if (e is SessionConnected) dispatcher.Post(() => _status.Value = "");
        };
        _error.Value = "";
        _status.Value = "正在连接…";
        _session.Value = session;

        string error = "";
        using (rdpClipboard is null ? null : new Timer(_ => dispatcher.Post(rdpClipboard.Poll), null, RdpClipboard.PollInterval, RdpClipboard.PollInterval))
        {
            try { await session.RunAsync(stop.Token); }
            catch (Exception e) { error = e.Message; } // async void：任何异常都要变成界面上的提示，否则进程会退出
        }
        dispatcher.Post(() =>
        {
            textSync?.Dispose();
            if (rdpClipboard is not null) _ = ReleaseAsync(rdpClipboard, host);
            AnswerPrompt(false);
            (_stop, _textSync) = (null, null);
            _session.Value = null;
            _error.Value = error;
            _status.Value = error.Length > 0 ? "已断开" : "";
            if (error.Length == 0) Ended?.Invoke(this);
        });
    }

    public void Disconnect()
    {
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
