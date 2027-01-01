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

    readonly State<bool> _transferFiles = new(false), _useMicrophone = new(false), _resizeRemote = new(false),
        _requireEncryption = new(false), _viewOnly = new(false), _commandAsControl = new(false), _autoReconnect = new(true);
    readonly State<string> _kerberosKdc = new(""), _macAddress = new(""), _message = new("");
    readonly State<(int Width, int Height)> _desktopSize = new((0, 0));
    readonly State<bool> _customSize = new(false), _exclusive = new(false), _actualSize = new(false), _compress = new(false);
    readonly State<string> _customWidth = new(""), _customHeight = new(""), _sharedFolder = new(""), _startCommand = new(""), _environment = new(""),
        _keepAlive = new(""), _proxyAddress = new(""), _logFolder = new("");
    readonly State<int> _effects = new(0), _audio = new(0), _desktopScale = new(0);
    readonly State<uint> _keyboard = new(0);
    readonly State<PictureQuality> _quality = new(PictureQuality.Auto);
    readonly State<ProxyKind> _proxy = new(ProxyKind.None);

    static readonly string[] AudioChoices = ["在本机播放", "在远端的电脑上播放", "不播放"];
    static readonly string[] EffectChoices = ["由远端决定", "全部打开", "全部关闭（网络较慢时）"];
    static readonly string[] QualityChoices = ["自动（按网速调整）", "最清晰（不损失画质）", "均衡", "最流畅（省流量）"];
    static readonly string[] ColorChoices = ["最清晰（32 位色）", "最流畅（16 位色，省流量）"];
    static readonly string[] ProxyChoices = ["不使用", "SOCKS5", "HTTP"];
    static readonly int[] CommonScales = [0, 100, 125, 150, 175, 200, 250, 300];
    static readonly (uint Id, string Name)[] CommonKeyboards =
    [
        (0, "由远端决定"), (0x804, "中文（简体）"), (0x404, "中文（繁体）"), (0x409, "英语（美国）"), (0x809, "英语（英国）"), (0x411, "日语"), (0x412, "韩语"),
        (0x407, "德语"), (0x40c, "法语"), (0x40a, "西班牙语"), (0x410, "意大利语"), (0x416, "葡萄牙语（巴西）"), (0x419, "俄语"),
    ];

    List<int> DesktopScales => CommonScales.Contains(_desktopScale.Value) ? [.. CommonScales] : [.. CommonScales, _desktopScale.Value];
    List<string> DesktopScaleNames => [.. DesktopScales.Select(s => s == 0 ? "和本机屏幕一样" : $"{s}%")];

    List<(uint Id, string Name)> Keyboards => CommonKeyboards.Any(k => k.Id == _keyboard.Value) ? [.. CommonKeyboards] : [.. CommonKeyboards, (_keyboard.Value, $"编号 {_keyboard.Value:X8}")];

    async void PickFolder(State<string> target)
    {
        try
        {
            if (await Root!.Host!.Platform.Files.OpenFolderAsync(new FilePickerOptions { Title = "选择文件夹" }) is { Path: { Length: > 0 } path }) target.Value = path;
        }
        catch (Exception e) { _error.Value = "选择文件夹失败：" + e.Message; } // async void：不能让程序退出
    }

    /// <summary>检查要自己填写的选项，返回第一个问题；都没有问题时返回 null。</summary>
    string? FindOptionError()
    {
        if (_protocol.Value == RemoteProtocol.Rdp && _customSize.Value && CustomSize is null) return "自定义的桌面尺寸应是 200 到 8192 之间的宽和高";
        if (_protocol.Value != RemoteProtocol.Ssh) return null;
        if (_keepAlive.Value.Trim() is { Length: > 0 } text && !(int.TryParse(text, out int seconds) && seconds is >= 1 and <= 3600)) return "保活间隔应是 1 到 3600 秒";
        if (_proxy.Value != ProxyKind.None && ProxyAddress is null) return "代理要写成“地址:端口”，例如 127.0.0.1:1080";
        return null;
    }

    (int Width, int Height)? CustomSize =>
        int.TryParse(_customWidth.Value, out int width) && int.TryParse(_customHeight.Value, out int height) && width is >= 200 and <= 8192 && height is >= 200 and <= 8192 ? (width, height) : null;

    (string Host, int Port)? ProxyAddress
    {
        get
        {
            string text = _proxyAddress.Value.Trim();
            int colon = text.LastIndexOf(':');
            return colon > 0 && int.TryParse(text.AsSpan(colon + 1), out int port) && port is >= 1 and <= 65535 ? (text[..colon].Trim('[', ']'), port) : null;
        }
    }
    readonly State<List<string>> _knownKeys = new([]);
    readonly State<bool> _needsPassphrase = new(false);
    readonly State<bool> _moreOptions = new(false), _showKeys = new(false);

    void EditOptions(ConnectionProfile profile)
    {
        _transferFiles.Value = profile.TransferFiles;
        _useMicrophone.Value = profile.UseMicrophone;
        _resizeRemote.Value = profile.ResizeRemote;
        _requireEncryption.Value = profile.RequireEncryption;
        _viewOnly.Value = profile.ViewOnly;
        _commandAsControl.Value = profile.CommandAsControl;
        _autoReconnect.Value = profile.AutoReconnect;
        _kerberosKdc.Value = profile.KerberosKdc;
        _macAddress.Value = profile.MacAddress;
        _desktopSize.Value = (profile.DesktopWidth, profile.DesktopHeight);
        _customSize.Value = false;
        (_customWidth.Value, _customHeight.Value) = ("", "");
        _desktopScale.Value = profile.DesktopScale;
        _keyboard.Value = profile.KeyboardLayout;
        _effects.Value = profile.LowBandwidth ? 2 : profile.FullEffects ? 1 : 0;
        _audio.Value = profile.PlayAudio ? 0 : profile.PlayAudioRemotely ? 1 : 2;
        _sharedFolder.Value = profile.SharedFolder ?? "";
        _quality.Value = profile.PreferSmoothness && profile.Quality == PictureQuality.Auto ? PictureQuality.Fast : profile.Quality;
        _exclusive.Value = profile.IsExclusive;
        _actualSize.Value = profile.ActualSize;
        _compress.Value = profile.Compress;
        _startCommand.Value = profile.StartCommand ?? "";
        _environment.Value = profile.Environment ?? "";
        _keepAlive.Value = profile.KeepAliveSeconds > 0 ? profile.KeepAliveSeconds.ToString() : "";
        _proxy.Value = profile.Proxy;
        _proxyAddress.Value = profile.Proxy == ProxyKind.None ? "" : $"{(profile.ProxyHost.Contains(':') ? $"[{profile.ProxyHost}]" : profile.ProxyHost)}:{profile.ProxyPort}";
        _logFolder.Value = profile.LogFolder ?? "";
        _message.Value = "";
        EditSsh(profile);
    }

    ConnectionProfile ReadOptions(ConnectionProfile profile)
    {
        var size = _customSize.Value && CustomSize is { } custom ? custom : _desktopSize.Value;
        bool rdp = profile.Protocol == RemoteProtocol.Rdp, vnc = profile.Protocol == RemoteProtocol.Vnc, ssh = profile.Protocol == RemoteProtocol.Ssh;
        return profile with
        {
            TransferFiles = rdp && _transferFiles.Value,
            UseMicrophone = rdp && _useMicrophone.Value,
            LowBandwidth = rdp && _effects.Value == 2,
            FullEffects = rdp && _effects.Value == 1,
            PlayAudio = !rdp || _audio.Value == 0,
            PlayAudioRemotely = rdp && _audio.Value == 1,
            KeyboardLayout = rdp ? _keyboard.Value : 0,
            SharedFolder = rdp ? _sharedFolder.Value.Trim() : "",
            DesktopScale = rdp ? _desktopScale.Value : 0,
            KerberosKdc = rdp ? _kerberosKdc.Value.Trim() : "",
            DesktopWidth = rdp ? size.Width : 0,
            DesktopHeight = rdp ? size.Height : 0,
            ResizeRemote = vnc && _resizeRemote.Value,
            PreferSmoothness = vnc && _quality.Value == PictureQuality.Fast, // 0.2.1 和更早的版本只认得这一项
            Quality = vnc ? _quality.Value : rdp && _quality.Value == PictureQuality.Fast ? PictureQuality.Fast : PictureQuality.Auto,
            IsExclusive = vnc && _exclusive.Value,
            ActualSize = !ssh && _actualSize.Value,
            Compress = ssh && _compress.Value,
            StartCommand = ssh ? _startCommand.Value.Trim() : "",
            Environment = ssh ? _environment.Value.Trim() : "",
            KeepAliveSeconds = ssh && int.TryParse(_keepAlive.Value, out int seconds) ? seconds : 0,
            Proxy = ssh && _jumpId.Value is null ? _proxy.Value : ProxyKind.None,
            ProxyHost = ssh && _jumpId.Value is null && _proxy.Value != ProxyKind.None ? ProxyAddress?.Host ?? "" : "",
            ProxyPort = ssh && _jumpId.Value is null && _proxy.Value != ProxyKind.None ? ProxyAddress?.Port ?? 0 : 0,
            LogFolder = ssh ? _logFolder.Value.Trim() : "",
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

    List<string> DesktopSizeNames => [.. DesktopSizes.Select(s => s.Width == 0 ? "跟随窗口" : $"{s.Width} × {s.Height}"), "自定义…"];

    int DesktopSizeIndex => _customSize.Value ? DesktopSizes.Count : DesktopSizes.IndexOf(_desktopSize.Value);

    void SelectDesktopSize(int index)
    {
        if (index < 0) return;
        _customSize.Value = index == DesktopSizes.Count;
        if (!_customSize.Value) _desktopSize.Value = DesktopSizes[index];
    }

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
