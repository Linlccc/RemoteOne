using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>连接的其他选项、特殊按键、网络唤醒和导入导出。</summary>
public sealed partial class MainPage
{
    static readonly (int Width, int Height)[] CommonSizes = [(0, 0), (1280, 720), (1600, 900), (1920, 1080), (2560, 1440), (3840, 2160)];

    internal static readonly (string Id, string Label, (string Code, string Key)[] Keys)[] SpecialKeys =
    [
        ("ctrl-alt-del", "Ctrl+Alt+Del", [("ControlLeft", "Control"), ("AltLeft", "Alt"), ("Delete", "Delete")]),
        ("win", "Win", [("MetaLeft", "Meta")]),
        ("win-r", "Win+R", [("MetaLeft", "Meta"), ("KeyR", "r")]),
        ("win-l", "Win+L", [("MetaLeft", "Meta"), ("KeyL", "l")]),
        ("alt-tab", "Alt+Tab", [("AltLeft", "Alt"), ("Tab", "Tab")]),
        ("alt-f4", "Alt+F4", [("AltLeft", "Alt"), ("F4", "F4")]),
        ("ctrl-shift-esc", "Ctrl+Shift+Esc", [("ControlLeft", "Control"), ("ShiftLeft", "Shift"), ("Escape", "Escape")]),
        ("print-screen", "Print Screen", [("PrintScreen", "PrintScreen")]),
    ];

    readonly State<bool> _transferFiles = new(false), _useMicrophone = new(false), _lowBandwidth = new(false), _resizeRemote = new(false), _preferSmoothness = new(false),
        _requireEncryption = new(false), _viewOnly = new(false), _commandAsControl = new(false), _autoReconnect = new(true);
    readonly State<string> _kerberosKdc = new(""), _macAddress = new(""), _message = new("");
    readonly State<(int Width, int Height)> _desktopSize = new((0, 0));
    readonly State<List<string>> _knownKeys = new([]);
    readonly State<bool> _needsPassphrase = new(false);
    readonly State<bool> _moreOptions = new(false), _showKeys = new(false);

    void EditOptions(ConnectionProfile profile)
    {
        _transferFiles.Value = profile.TransferFiles;
        _useMicrophone.Value = profile.UseMicrophone;
        _lowBandwidth.Value = profile.LowBandwidth;
        _resizeRemote.Value = profile.ResizeRemote;
        _preferSmoothness.Value = profile.PreferSmoothness;
        _requireEncryption.Value = profile.RequireEncryption;
        _viewOnly.Value = profile.ViewOnly;
        _commandAsControl.Value = profile.CommandAsControl;
        _autoReconnect.Value = profile.AutoReconnect;
        _kerberosKdc.Value = profile.KerberosKdc;
        _macAddress.Value = profile.MacAddress;
        _desktopSize.Value = (profile.DesktopWidth, profile.DesktopHeight);
        _message.Value = "";
        EditSsh(profile);
    }

    ConnectionProfile ReadOptions(ConnectionProfile profile)
    {
        bool rdp = profile.Protocol == RemoteProtocol.Rdp, vnc = profile.Protocol == RemoteProtocol.Vnc, ssh = profile.Protocol == RemoteProtocol.Ssh;
        return profile with
        {
            TransferFiles = rdp && _transferFiles.Value,
            UseMicrophone = rdp && _useMicrophone.Value,
            LowBandwidth = rdp && _lowBandwidth.Value,
            KerberosKdc = rdp ? _kerberosKdc.Value.Trim() : "",
            DesktopWidth = rdp ? _desktopSize.Value.Width : 0,
            DesktopHeight = rdp ? _desktopSize.Value.Height : 0,
            ResizeRemote = vnc && _resizeRemote.Value,
            PreferSmoothness = vnc && _preferSmoothness.Value,
            RequireEncryption = vnc && _requireEncryption.Value,
            ViewOnly = (rdp || vnc) && _viewOnly.Value,
            CommandAsControl = _commandAsControl.Value,
            AutoReconnect = _autoReconnect.Value,
            JumpId = _jumpId.Value,
            ForwardAgent = ssh && _forwardAgent.Value,
            FilesId = ssh ? null : _filesId.Value,
            Forwards = ssh ? _forwards.Value : [],
            MacAddress = _macAddress.Value.Trim(),
        };
    }

    string PasswordLabel => _protocol.Value != RemoteProtocol.Ssh ? "密码" : (SelectedCredential?.KeyFile ?? _keyFile.Value.Trim()) switch
    {
        "" => "密码",
        var key when SshAgent.IsAgent(key) => "密码（用 ssh-agent 时不填）",
        _ => "密钥口令（没有可留空）",
    };

    /// <summary>常用尺寸；当前连接用了别的（例如从 .rdp 导入）时也列出来。</summary>
    List<(int Width, int Height)> DesktopSizes =>
        CommonSizes.Contains(_desktopSize.Value) ? [.. CommonSizes] : [.. CommonSizes, _desktopSize.Value];

    List<string> DesktopSizeNames => [.. DesktopSizes.Select(s => s.Width == 0 ? "跟随窗口" : $"{s.Width} × {s.Height}")];

    /// <summary>发送后把焦点还给画面，用户可以接着打字（例如 Win+R 之后）。</summary>
    internal void SendKeys(DesktopSession session, (string Code, string Key)[] keys)
    {
        foreach (var (code, key) in keys) session.SendKey(new(code, key, true));
        foreach (var (code, key) in keys.Reverse()) session.SendKey(new(code, key, false));
        _active.Value?.FocusRemote();
    }

    async void Wake()
    {
        try
        {
            await WakeOnLan.SendAsync(_macAddress.Value);
            (_error.Value, _message.Value) = ("", "已发送唤醒消息，对方开机通常要等一会儿");
        }
        catch (Exception e) { (_error.Value, _message.Value) = (e.Message, ""); }
    }

    // ---------------------------------------------------------------- 已信任的证书

    bool HasTrustedCertificate
    {
        get
        {
            if (!int.TryParse(_port.Value, out int port)) return false;
            try { return TrustedEndpoints(port).Exists(e => _trust.Find(e) is not null); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return false; }
        }
    }

    List<string> TrustedEndpoints(int port)
    {
        string host = _host.Value.Trim();
        if (_protocol.Value == RemoteProtocol.Ssh) return [CertificateTrustStore.SshEndpoint(host, port)];
        string via = _profiles.Value.Find(p => p.Id == _jumpId.Value) is { } jump ? CertificateTrustStore.Endpoint(jump.Host, jump.Port) : "";
        return [CertificateTrustStore.Endpoint(host, port, via), CertificateTrustStore.MacEndpoint(host, port, via)];
    }

    void ForgetCertificate()
    {
        try
        {
            TrustedEndpoints(int.Parse(_port.Value)).ForEach(_trust.Remove);
            (_error.Value, _message.Value) = ("", _protocol.Value == RemoteProtocol.Ssh ? "已清除，下次连接会重新确认指纹" : "已清除，下次连接会重新确认证书");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _error.Value = "清除失败：" + e.Message; }
    }
}
