using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Rdp;
using RemoteOne.Core.Vnc;

namespace RemoteOne;

public partial class MainPage
{
    const int ToolbarHeight = 44;

    readonly State<List<ConnectionProfile>> _profiles = new([]);
    readonly State<Guid?> _editingId = new(null);
    readonly State<RemoteProtocol> _protocol = new(RemoteProtocol.Rdp);
    readonly State<string> _host = new(""), _port = new("3389"), _username = new(""), _password = new(""), _domain = new(""), _name = new("");
    readonly State<bool> _syncClipboard = new(true);
    readonly State<string> _error = new(""), _status = new(""), _sessionTitle = new("");
    readonly State<RemoteSession?> _session = new(null);
    readonly State<CertificatePrompt?> _prompt = new(null);

    ProfileStore _store = null!;
    CertificateTrustStore _trust = null!;
    CancellationTokenSource? _stop;
    TaskCompletionSource<bool>? _promptAnswer;

    /// <summary>连接列表与已信任证书的存放目录。</summary>
    public string DataDirectory { get; set; } = "";

    protected override void OnMount()
    {
        _store = new ProfileStore(Path.Combine(DataDirectory, "connections.json"));
        _trust = new CertificateTrustStore(Path.Combine(DataDirectory, "trusted-certificates.json"));
        try { _profiles.Value = _store.Load(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _error.Value = "读取连接列表失败：" + e.Message;
        }
    }

    protected override void OnUnmount() => Disconnect();

    // ---------------------------------------------------------------- 编辑

    void NewProfile() => Edit(new ConnectionProfile { Port = ConnectionProfile.DefaultPort(RemoteProtocol.Rdp) }, saved: false);

    void Edit(ConnectionProfile profile) => Edit(profile, saved: true);

    void Edit(ConnectionProfile profile, bool saved)
    {
        _editingId.Value = saved ? profile.Id : null;
        _protocol.Value = profile.Protocol;
        _host.Value = profile.Host;
        _port.Value = profile.Port.ToString();
        _username.Value = profile.Username;
        _domain.Value = profile.Domain;
        _name.Value = profile.Name;
        _syncClipboard.Value = profile.SyncClipboard;
        _password.Value = "";
        _error.Value = "";
    }

    void SetProtocol(RemoteProtocol protocol)
    {
        // 端口还是默认值时跟着协议走，用户改过的不动
        if (_port.Value == ConnectionProfile.DefaultPort(_protocol.Value).ToString())
            _port.Value = ConnectionProfile.DefaultPort(protocol).ToString();
        _protocol.Value = protocol;
    }

    ConnectionProfile? ReadForm()
    {
        string host = _host.Value.Trim();
        if (host.Length == 0) { _error.Value = "请填写主机名或 IP 地址"; return null; }
        if (!int.TryParse(_port.Value, out int port) || port is < 1 or > 65535) { _error.Value = "端口应是 1 到 65535 的数字"; return null; }
        _error.Value = "";
        return new ConnectionProfile
        {
            Id = _editingId.Value ?? Guid.NewGuid(),
            Name = _name.Value.Trim(),
            Protocol = _protocol.Value,
            Host = host,
            Port = port,
            Username = _username.Value.Trim(),
            Domain = _protocol.Value == RemoteProtocol.Rdp ? _domain.Value.Trim() : "",
            SyncClipboard = _syncClipboard.Value,
        };
    }

    void Save()
    {
        if (ReadForm() is not { } profile) return;
        List<ConnectionProfile> next = [.. _profiles.Value];
        int index = next.FindIndex(p => p.Id == profile.Id);
        if (index >= 0) next[index] = profile;
        else next.Add(profile);
        if (Store(next)) _editingId.Value = profile.Id;
    }

    void Delete()
    {
        if (Store([.. _profiles.Value.Where(p => p.Id != _editingId.Value)])) NewProfile();
    }

    bool Store(List<ConnectionProfile> next)
    {
        try
        {
            _store.Save(next);
            _profiles.Value = next;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _error.Value = "保存失败：" + e.Message;
            return false;
        }
    }

    // ---------------------------------------------------------------- 会话

    async void Connect()
    {
        if (_session.Value is not null || Root is not { Host.Dispatcher: { } dispatcher } root || ReadForm() is not { } profile) return;
        if (profile.Protocol == RemoteProtocol.Rdp && (profile.Username.Length == 0 || _password.Value.Length == 0))
        {
            _error.Value = "RDP 需要用户名和密码";
            return;
        }

        var credentials = new Credentials(profile.Username, _password.Value, profile.Domain);
        RemoteSession session;
        RdpClipboard? rdpClipboard = null;
        if (profile.Protocol == RemoteProtocol.Vnc)
        {
            session = new VncSession(profile.Host, profile.Port, credentials, profile.SyncClipboard);
        }
        else
        {
            if (profile.SyncClipboard) rdpClipboard = RdpClipboard.TryCreate();
            var viewport = root.RootElement.GetBoundingClientRect();
            session = new RdpSession(profile.Host, profile.Port, credentials, (int)viewport.Width, (int)viewport.Height - ToolbarHeight,
                _trust, prompt => AskAsync(dispatcher, prompt), rdpClipboard);
        }
        using var textSync = session.SyncsClipboardText ? new ClipboardTextSync(session, root.Host) : null;
        session.EventRaised += e =>
        {
            if (e is SessionConnected) dispatcher.Post(() => _status.Value = "已连接");
        };
        using var clipboardPoll = rdpClipboard is null ? null
            : new Timer(_ => dispatcher.Post(rdpClipboard.Poll), null, RdpClipboard.PollInterval, RdpClipboard.PollInterval);

        using var stop = _stop = new CancellationTokenSource();
        _sessionTitle.Value = profile.DisplayName;
        _status.Value = "正在连接…";
        _session.Value = session;
        string error = "";
        try { await session.RunAsync(stop.Token); }
        catch (Exception e) { error = e.Message; } // async void：任何异常都要变成界面上的提示，否则进程会退出
        dispatcher.Post(() =>
        {
            if (ReferenceEquals(_stop, stop)) _stop = null;
            if (rdpClipboard is not null) _ = ReleaseAsync(rdpClipboard, root.Host);
            AnswerPrompt(false);
            _session.Value = null;
            _password.Value = error.Length > 0 ? _password.Value : "";
            _error.Value = error;
        });
    }

    /// <summary>macOS 后端释放时会清空它写入的内容；把从远端复制来的文字放回去，断开后还能粘贴。</summary>
    static async Task ReleaseAsync(RdpClipboard rdpClipboard, UIHost host)
    {
        var system = OperatingSystem.IsMacOS() ? host.Window.Clipboard : null;
        string? text = system is null ? null : await system.GetTextAsync();
        rdpClipboard.Dispose();
        if (text is not null && await system!.GetTextAsync() is null) await system.SetTextAsync(text);
    }

    void Disconnect()
    {
        AnswerPrompt(false);
        _stop?.Cancel();
    }

    /// <summary>在网络线程上调用：把确认框切到界面线程，等用户回答。</summary>
    Task<bool> AskAsync(AwAUI.Threading.IDispatcher dispatcher, CertificatePrompt prompt)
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

    void AnswerPrompt(bool trust)
    {
        _prompt.Value = null;
        _promptAnswer?.TrySetResult(trust);
        _promptAnswer = null;
    }

    void SendCtrlAltDel()
    {
        if (_session.Value is not { } session) return;
        (string Code, string Key)[] keys = [("ControlLeft", "Control"), ("AltLeft", "Alt"), ("Delete", "Delete")];
        foreach (var (code, key) in keys) session.SendKey(new(code, key, true));
        foreach (var (code, key) in keys.Reverse()) session.SendKey(new(code, key, false));
    }

    void ToggleFullScreen()
    {
        if (HostWindow is { } window)
            window.WindowState = window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
    }
}
