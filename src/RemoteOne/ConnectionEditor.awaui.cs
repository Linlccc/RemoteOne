using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>添加和修改电脑。选项分成几页，每种连接方式只显示用得上的。</summary>
public sealed partial class ConnectionEditor
{
    enum FormPage { General, Display, Terminal, Local, Forward, Network }

    public Shell Shell { get; set; } = null!;
    public EditRequest Request { get; set; } = null!;
    Workspace Workspace => Shell.Workspace;

    readonly State<FormPage> _page = new(FormPage.General);
    readonly State<ConnectionProfile> _draft = new(new());
    readonly State<string> _error = new(""), _password = new("");
    readonly State<bool> _remember = new(false), _asksPassword = new(false), _credentialOpen = new(false);

    // 要先检查格式才能写进连接的，单独保存输入的文字
    readonly State<string> _port = new(""), _customWidth = new(""), _customHeight = new(""), _keepAlive = new(""), _proxyAddress = new("");
    readonly State<bool> _customSize = new(false);
    readonly State<PortForwardKind> _forwardKind = new(PortForwardKind.Local);
    readonly State<string> _forwardListen = new(""), _forwardTarget = new("");
    List<string> _keys = [];

    ConnectionProfile Draft => _draft.Value;

    bool IsNew => !Workspace.Profiles.Exists(p => p.Id == Request.Profile.Id);

    void Set(Func<ConnectionProfile, ConnectionProfile> change)
    {
        _draft.Value = change(_draft.Value);
        _error.Value = ""; // 改了就不再是刚才那个问题
    }

    bool _started;

    /// <summary>第一次显示之前按传进来的内容填好。</summary>
    void Start()
    {
        _started = true;
        var profile = Request.Profile;
        if (profile.PreferSmoothness && profile.Quality == PictureQuality.Auto) profile = profile with { Quality = PictureQuality.Fast };
        _draft.Value = profile;
        _port.Value = profile.Port.ToString();
        _keepAlive.Value = profile.KeepAliveSeconds > 0 ? profile.KeepAliveSeconds.ToString() : "";
        _proxyAddress.Value = profile.Proxy == ProxyKind.None ? "" : $"{(profile.ProxyHost.Contains(':') ? $"[{profile.ProxyHost}]" : profile.ProxyHost)}:{profile.ProxyPort}";
        (_password.Value, _error.Value) = (Request.Password, Request.Error);
        _keys = Workspace.FindKeys();
    }

    static readonly List<SegmentedOption> Protocols = [new("Rdp", "RDP（Windows）"), new("Vnc", "VNC（Mac / Linux）"), new("Ssh", "SSH（命令行）")];
    static readonly List<SegmentedOption> ForwardKinds = [new("Local", "本机 → 服务器"), new("Remote", "服务器 → 本机"), new("Dynamic", "SOCKS 代理")];
    static readonly string[] AudioChoices = ["在本机播放", "在远端的电脑上播放", "不播放"];
    static readonly string[] EffectChoices = ["由远端决定", "全部打开", "全部关闭（网络较慢时）"];
    static readonly string[] QualityChoices = ["自动（按网速调整）", "最清晰（不损失画质）", "均衡", "最流畅（省流量）"];
    static readonly string[] ColorChoices = ["最清晰（32 位色）", "最流畅（16 位色，省流量）"];
    static readonly string[] ProxyChoices = ["不使用", "SOCKS5", "HTTP"];
    static readonly (int Width, int Height)[] CommonSizes = [(0, 0), (1280, 720), (1600, 900), (1920, 1080), (2560, 1440), (3840, 2160)];
    static readonly int[] CommonScales = [0, 100, 125, 150, 175, 200, 250, 300];
    static readonly (uint Id, string Name)[] CommonKeyboards =
    [
        (0, "由远端决定"), (0x804, "中文（简体）"), (0x404, "中文（繁体）"), (0x409, "英语（美国）"), (0x809, "英语（英国）"), (0x411, "日语"), (0x412, "韩语"),
        (0x407, "德语"), (0x40c, "法语"), (0x40a, "西班牙语"), (0x410, "意大利语"), (0x416, "葡萄牙语（巴西）"), (0x419, "俄语"),
    ];

    // 当前的值不在常用的里面时（例如从 .rdp 导入），也列出来
    (int Width, int Height) Size => (Request.Profile.DesktopWidth, Request.Profile.DesktopHeight);
    List<(int Width, int Height)> DesktopSizes => CommonSizes.Contains(Size) ? [.. CommonSizes] : [.. CommonSizes, Size];
    List<int> DesktopScales => CommonScales.Contains(Request.Profile.DesktopScale) ? [.. CommonScales] : [.. CommonScales, Request.Profile.DesktopScale];
    List<(uint Id, string Name)> Keyboards => Request.Profile.KeyboardLayout is var own && CommonKeyboards.Any(k => k.Id == own) ? [.. CommonKeyboards] : [.. CommonKeyboards, (own, $"编号 {own:X8}")];

    List<(FormPage Page, string Label)> Pages => Draft.Protocol == RemoteProtocol.Ssh
        ? [(FormPage.General, "常规"), (FormPage.Terminal, "命令行"), (FormPage.Forward, "端口转发"), (FormPage.Network, "网络")]
        : [(FormPage.General, "常规"), (FormPage.Display, "画面"), (FormPage.Local, "本机资源"), (FormPage.Network, "网络")];

    void SetProtocol(RemoteProtocol protocol)
    {
        // 端口还是默认值时跟着协议走，用户改过的不动
        if (_port.Value == ConnectionProfile.DefaultPort(Draft.Protocol).ToString()) _port.Value = ConnectionProfile.DefaultPort(protocol).ToString();
        Set(p => p with { Protocol = protocol });
    }

    // ---------------------------------------------------------------- 桌面尺寸

    List<string> DesktopSizeNames => [.. DesktopSizes.Select(s => s.Width == 0 ? "跟随窗口" : $"{s.Width} × {s.Height}"), "自定义…"];

    int DesktopSizeIndex => _customSize.Value ? DesktopSizes.Count : DesktopSizes.IndexOf((Draft.DesktopWidth, Draft.DesktopHeight));

    void SelectDesktopSize(int index)
    {
        _customSize.Value = index == DesktopSizes.Count;
        if (!_customSize.Value) Set(p => p with { DesktopWidth = DesktopSizes[index].Width, DesktopHeight = DesktopSizes[index].Height });
    }

    (int Width, int Height)? CustomSize =>
        int.TryParse(_customWidth.Value, out int width) && int.TryParse(_customHeight.Value, out int height) && width is >= 200 and <= 8192 && height is >= 200 and <= 8192 ? (width, height) : null;

    // ---------------------------------------------------------------- 登录方式

    SavedCredential? Credential => Workspace.CredentialOf(Draft);

    List<string> CredentialChoices => ["每次询问密码", .. Workspace.Credentials.Select(c => c.DisplayName)];

    int CredentialIndex => Workspace.Credentials.FindIndex(c => c.Id == Draft.CredentialId) + 1;

    void SelectCredential(Guid? id)
    {
        Set(p => p with { CredentialId = id });
        _password.Value = "";
        _remember.Value = _asksPassword.Value = false;
    }

    string PasswordLabel => PasswordDialog.LabelFor(Draft, Credential);

    // ---------------------------------------------------------------- 关联的 SSH 连接：跳板机，以及给画面会话传文件的

    /// <summary>可以关联的：列表里其他的 SSH 连接。</summary>
    List<ConnectionProfile> SshHosts => [.. Workspace.Profiles.Where(p => p.Protocol == RemoteProtocol.Ssh && p.Id != Draft.Id)];

    bool IsMissing(Guid? link) => link is not null && !SshHosts.Exists(p => p.Id == link);

    List<string> LinkChoices(Guid? link, string none) =>
        [none, .. SshHosts.Select(p => p.DisplayName), .. IsMissing(link) ? ["（已经从列表里删除）"] : Array.Empty<string>()];

    int LinkIndex(Guid? link) => IsMissing(link) ? SshHosts.Count + 1 : SshHosts.FindIndex(p => p.Id == link) + 1;

    void SelectLink(int index, Action<Guid?> select)
    {
        if (index <= SshHosts.Count) select(index == 0 ? null : SshHosts[index - 1].Id);
    }

    // ---------------------------------------------------------------- 端口转发

    string ForwardHint => _forwardKind.Value switch
    {
        PortForwardKind.Local => "访问本机的这个端口，等于由服务器去访问目标。目标只写端口时，指服务器自己。",
        PortForwardKind.Remote => "在服务器上访问这个端口，等于由本机去访问目标。服务器上的其他用户也能用它，请只对信任的服务器打开。",
        _ => "把程序的 SOCKS5 代理设成 127.0.0.1 和这个端口，它的网络访问就由服务器发出。",
    };

    /// <summary>填到一半没点“添加”就保存时也算上；内容不对时返回 false。</summary>
    bool AddForward()
    {
        string listen = _forwardListen.Value.Trim(), target = _forwardTarget.Value.Trim();
        if (listen.Length == 0 && target.Length == 0) return true;
        var (host, port) = ("", 0);
        if (_forwardKind.Value != PortForwardKind.Dynamic)
        {
            int colon = target.LastIndexOf(':');
            host = colon < 0 ? "127.0.0.1" : target[..colon].Trim('[', ']', ' ');
            _ = int.TryParse(target[(colon + 1)..], out port);
        }
        var forward = new PortForward(_forwardKind.Value, int.TryParse(listen, out int number) ? number : 0, host, port);
        if (!forward.IsValid)
            return Refuse(FormPage.Forward, "forward-listen", forward.Kind == PortForwardKind.Dynamic ? "代理的端口应是 1 到 65535 的数字" : "端口转发要填写监听的端口和目标，目标的写法是“地址:端口”");
        bool isRemote = forward.Kind == PortForwardKind.Remote;
        if (Draft.Forwards.Exists(f => f.ListenPort == forward.ListenPort && f.Kind == PortForwardKind.Remote == isRemote))
            return Refuse(FormPage.Forward, "forward-listen", $"端口 {forward.ListenPort} 已经在转发列表里");
        Set(p => p with { Forwards = [.. p.Forwards, forward] });
        _forwardListen.Value = _forwardTarget.Value = _error.Value = "";
        return true;
    }

    // ---------------------------------------------------------------- 检查、保存和连接

    void Fail(string error) => _error.Value = error;

    /// <summary>翻到有问题的那一页，把焦点放在要改的地方。</summary>
    bool Refuse(FormPage page, string field, string error)
    {
        (_page.Value, _error.Value) = (page, error);
        Root?.Host?.Dispatcher?.Post(() => { if (Root is { } root) Ui.Modal.Find(root.RootElement, field)?.Focus(); });
        return false;
    }

    (string Host, int Port)? ProxyAddress
    {
        get
        {
            string text = _proxyAddress.Value.Trim();
            int colon = text.LastIndexOf(':');
            return colon > 0 && int.TryParse(text.AsSpan(colon + 1), out int port) && port is >= 1 and <= 65535 ? (text[..colon].Trim('[', ']'), port) : null;
        }
    }

    /// <summary>内容不对时说明原因并返回 null。别的连接方式才有的选项不保存。</summary>
    ConnectionProfile? Read()
    {
        var p = Draft;
        bool rdp = p.Protocol == RemoteProtocol.Rdp, vnc = p.Protocol == RemoteProtocol.Vnc, ssh = p.Protocol == RemoteProtocol.Ssh, proxied = ssh && p.JumpId is null && p.Proxy != ProxyKind.None;
        int seconds = 0;
        if (p.Host.Trim().Length == 0) { Refuse(FormPage.General, "host", "请填写主机名或 IP 地址"); return null; }
        if (!int.TryParse(_port.Value, out int port) || port is < 1 or > 65535) { Refuse(FormPage.General, "port", "端口应是 1 到 65535 的数字"); return null; }
        if (p.MacAddress.Trim() is { Length: > 0 } mac && !WakeOnLan.IsValid(mac)) { Refuse(FormPage.Network, "mac-address", "网卡地址应是 12 位十六进制，例如 AA:BB:CC:DD:EE:FF"); return null; }
        if (rdp && _customSize.Value && CustomSize is null) { Refuse(FormPage.Display, "desktop-width", "自定义的桌面尺寸应是 200 到 8192 之间的宽和高"); return null; }
        if (ssh && _keepAlive.Value.Trim() is { Length: > 0 } text && !(int.TryParse(text, out seconds) && seconds is >= 1 and <= 3600)) { Refuse(FormPage.Network, "keep-alive", "保活间隔应是 1 到 3600 秒"); return null; }
        if (proxied && ProxyAddress is null) { Refuse(FormPage.Network, "proxy-address", "代理要写成“地址:端口”，例如 127.0.0.1:1080"); return null; }
        if (ssh && !AddForward()) return null;
        p = Draft; // 可能刚加了一条转发
        _error.Value = "";

        var credential = Credential;
        var size = _customSize.Value && CustomSize is { } custom ? custom : (Width: p.DesktopWidth, Height: p.DesktopHeight);
        return p with
        {
            Name = p.Name.Trim(),
            Group = Workspace.Groups.Find(g => g.Equals(p.Group.Trim(), StringComparison.OrdinalIgnoreCase)) ?? p.Group.Trim(),
            IsFavorite = Workspace.Profiles.Find(q => q.Id == p.Id)?.IsFavorite ?? p.IsFavorite,
            Host = p.Host.Trim(),
            Port = port,
            Username = credential?.Username ?? p.Username.Trim(),
            Domain = rdp ? credential?.Domain ?? p.Domain.Trim() : "",
            CredentialId = credential?.Id,
            KeyFile = ssh && credential is null ? p.KeyFile.Trim() : "",
            TransferFiles = rdp && p.TransferFiles,
            UseMicrophone = rdp && p.UseMicrophone,
            LowBandwidth = rdp && p.LowBandwidth,
            FullEffects = rdp && p.FullEffects,
            PlayAudio = !rdp || p.PlayAudio,
            PlayAudioRemotely = rdp && p.PlayAudioRemotely,
            KeyboardLayout = rdp ? p.KeyboardLayout : 0,
            SharedFolder = rdp ? p.SharedFolder.Trim() : "",
            DesktopScale = rdp ? p.DesktopScale : 0,
            KerberosKdc = rdp ? p.KerberosKdc.Trim() : "",
            DesktopWidth = rdp ? size.Width : 0,
            DesktopHeight = rdp ? size.Height : 0,
            ResizeRemote = vnc && p.ResizeRemote,
            PreferSmoothness = vnc && p.Quality == PictureQuality.Fast, // 0.2.1 和更早的版本只认得这一项
            Quality = vnc ? p.Quality : rdp && p.Quality == PictureQuality.Fast ? PictureQuality.Fast : PictureQuality.Auto,
            IsExclusive = vnc && p.IsExclusive,
            RequireEncryption = vnc && p.RequireEncryption,
            ActualSize = !ssh && p.ActualSize,
            ViewOnly = !ssh && p.ViewOnly,
            FilesId = ssh ? null : p.FilesId,
            Compress = ssh && p.Compress,
            StartCommand = ssh ? p.StartCommand.Trim() : "",
            Environment = ssh ? p.Environment.Trim() : "",
            KeepAliveSeconds = seconds,
            Proxy = proxied ? p.Proxy : ProxyKind.None,
            ProxyHost = proxied ? ProxyAddress!.Value.Host : "",
            ProxyPort = proxied ? ProxyAddress!.Value.Port : 0,
            LogFolder = ssh ? p.LogFolder.Trim() : "",
            ForwardAgent = ssh && p.ForwardAgent,
            Forwards = ssh ? p.Forwards : [],
            MacAddress = p.MacAddress.Trim(),
        };
    }

    void Save()
    {
        if (Read() is not { } profile) return;
        try
        {
            if (_remember.Value && profile.CredentialId is null) profile = Workspace.Remember(profile, _password.Value);
        }
        catch (Exception e) { _error.Value = "保存密码失败：" + e.Message; return; }
        if (!Workspace.Store(profile)) return;
        if (!Workspace.Search(Shell.Search.Value).Contains(profile)) Shell.Search.Value = ""; // 刚保存的要看得到
        Shell.CloseDialog();
    }

    void Connect()
    {
        if (Read() is not { } profile) return;
        try { Shell.Connect(profile, profile.CredentialId is null || _asksPassword.Value ? _password.Value : null, _remember.Value); }
        catch (NotReadyException e)
        {
            _asksPassword.Value = profile.CredentialId is not null && e.Missing != Missing.Settings;
            Refuse(FormPage.General, e.Missing == Missing.Settings ? "" : profile.CredentialId is null && profile.Username.Length == 0 ? "username" : "password", e.Message);
        }
    }

    void Delete()
    {
        Shell.CloseDialog();
        Workspace.Delete([Draft.Id]);
    }

    /// <summary>清除后这一行要消失，所以重画一次。</summary>
    void Distrust()
    {
        Workspace.Distrust(Draft with { Host = Draft.Host.Trim() });
        Invalidate();
    }

    async void PickFolder(Action<string> picked)
    {
        try
        {
            if (await Root!.Host!.Platform.Files.OpenFolderAsync(new FilePickerOptions { Title = "选择文件夹" }) is { Path: { Length: > 0 } path }) picked(path);
        }
        catch (Exception e) { _error.Value = "选择文件夹失败：" + e.Message; } // async void：不能让程序退出
    }
}
