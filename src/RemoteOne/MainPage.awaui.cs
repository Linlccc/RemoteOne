using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

public partial class MainPage
{
    const int ToolbarHeight = 44;

    readonly State<List<ConnectionProfile>> _profiles = new([]);
    readonly State<Guid?> _editingId = new(null);
    readonly State<RemoteProtocol> _protocol = new(RemoteProtocol.Rdp);
    readonly State<string> _host = new(""), _port = new("3389"), _username = new(""), _password = new(""), _domain = new(""), _name = new("");
    readonly State<bool> _syncClipboard = new(true), _playAudio = new(true);
    readonly State<string> _error = new("");
    readonly State<List<SessionTab>> _tabs = new([]);
    readonly State<SessionTab?> _active = new(null);

    ProfileStore _store = null!;
    CertificateTrustStore _trust = null!;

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

    protected override void OnUnmount()
    {
        foreach (var tab in _tabs.Value) tab.Disconnect();
    }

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
        _playAudio.Value = profile.PlayAudio;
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
            PlayAudio = _playAudio.Value,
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

    (int Width, int Height) ScreenSize()
    {
        var viewport = Root!.RootElement.GetBoundingClientRect();
        return ((int)viewport.Width, (int)viewport.Height - ToolbarHeight);
    }

    void Connect()
    {
        if (Root is not { Host: { Dispatcher: { } dispatcher } host } || ReadForm() is not { } profile) return;
        if (profile.Protocol == RemoteProtocol.Rdp && (profile.Username.Length == 0 || _password.Value.Length == 0))
        {
            _error.Value = "RDP 需要用户名和密码";
            return;
        }

        var tab = new SessionTab(profile, new Credentials(profile.Username, _password.Value, profile.Domain), host, dispatcher, _trust);
        tab.Ended += Close;
        NewProfile(); // 密码已交给标签；表单清空，留给下一条连接
        _tabs.Value = [.. _tabs.Value, tab];
        Activate(tab);
        Reconnect(tab);
    }

    void Reconnect(SessionTab tab)
    {
        var (width, height) = ScreenSize();
        tab.Connect(width, height);
    }

    /// <summary>切换标签；null 表示回到连接列表，已有会话在后台继续。</summary>
    void Activate(SessionTab? tab)
    {
        if (ReferenceEquals(_active.Value, tab)) return;
        if (_active.Value is { } previous) previous.IsActive = false;
        _active.Value = tab;
        if (tab is not null) tab.IsActive = true;
    }

    void Close(SessionTab tab)
    {
        int index = _tabs.Value.IndexOf(tab);
        if (index < 0) return; // 用户已经关掉，这是会话随后的结束通知
        List<SessionTab> rest = [.. _tabs.Value.Where(t => t != tab)];
        if (ReferenceEquals(_active.Value, tab)) Activate(rest.Count > 0 ? rest[Math.Min(index, rest.Count - 1)] : null);
        _tabs.Value = rest;
        tab.Disconnect();
    }

    /// <summary>连接失败后回到表单修改，密码一并带回去。</summary>
    void EditFailed(SessionTab tab)
    {
        Edit(tab.Profile, saved: _profiles.Value.Any(p => p.Id == tab.Profile.Id));
        _password.Value = tab.Password;
        Activate(null);
        Close(tab);
    }

    static void SendCtrlAltDel(RemoteSession session)
    {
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
