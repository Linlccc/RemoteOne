namespace RemoteOne.Core;

/// <summary>进入一台设备的方式。命令行和文件走的是同一个 SSH 服务。</summary>
public enum Way { Rdp, Vnc, Shell, Files }

/// <summary>设备上运行的系统，探测时从服务的自我介绍里看出来，只影响显示。</summary>
public enum SystemKind { Unknown, Windows, Mac, Linux }

public enum ProxyKind { None, Socks5, Http }

/// <summary>远端的声音在哪里放。</summary>
public enum SoundPlace { Here, There, Off }

/// <summary>RDP 桌面上的壁纸、动画等效果。</summary>
public enum DesktopEffects { Auto, None, All }

/// <summary>VNC 画面压缩到什么程度。</summary>
public enum PictureQuality
{
    /// <summary>按网速选。</summary>
    Auto,
    /// <summary>不用有损压缩。</summary>
    Best,
    Balanced,
    Fast,
}

/// <summary>
/// 一台设备，以及进入它的几种方式。地址、标签和默认的登录方式属于设备，每种方式只写自己特有的。
/// </summary>
public sealed record Device
{
    /// <summary>卡片有几种颜色可选。</summary>
    public const int TintCount = 8;

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Address { get; init; } = "";
    public List<string> Tags { get; init; } = [];
    public string Note { get; init; } = "";
    public SystemKind System { get; init; }

    /// <summary>卡片的颜色，0 到 <see cref="TintCount"/> - 1。</summary>
    public int Tint { get; init; }

    /// <summary>放在最前面，卡片也更大。</summary>
    public bool IsPinned { get; init; }

    /// <summary>登录用的账户；null 表示每次询问。某种方式可以另选一个，见 <see cref="WayOptions.AccountId"/>。</summary>
    public Guid? AccountId { get; init; }

    /// <summary>先登录这台设备的 SSH，再由它连过去；null 表示直接连。</summary>
    public Guid? ViaId { get; init; }

    /// <summary>用于网络唤醒的网卡地址，空表示不用。</summary>
    public string MacAddress { get; init; } = "";

    /// <summary>网络中断后自动重连。</summary>
    public bool AutoReconnect { get; init; } = true;

    public RdpWay? Rdp { get; init; }
    public VncWay? Vnc { get; init; }
    public SshWay? Ssh { get; init; }

    /// <summary>上次看到哪个文件夹，空表示登录后所在的那个。</summary>
    public string FilesPath { get; init; } = "";

    public DateTimeOffset? LastUsed { get; init; }

    /// <summary>上次用的方式，下次直接点卡片时还用它。</summary>
    public Way? LastWay { get; init; }

    public string DisplayName => Name.Length > 0 ? Name : Address;

    public List<Way> Ways =>
    [
        .. Rdp is null ? Array.Empty<Way>() : [Way.Rdp],
        .. Vnc is null ? Array.Empty<Way>() : [Way.Vnc],
        .. Ssh is null ? Array.Empty<Way>() : [Way.Shell, Way.Files],
    ];

    /// <summary>直接点卡片时用的方式：上次用的，没有用过时优先桌面。一种都没有时为 null。</summary>
    public Way? DefaultWay => Ways is not { Count: > 0 } ways ? null : LastWay is { } last && ways.Contains(last) ? last : ways[0];

    public WayOptions? this[Way way] => way switch { Way.Rdp => Rdp, Way.Vnc => Vnc, _ => Ssh };

    /// <summary>这种方式用哪个账户。</summary>
    public Guid? AccountFor(Way way) => this[way]?.AccountId ?? AccountId;

    /// <summary>换掉某种方式的设置；null 表示去掉这种方式。</summary>
    public Device With(Way way, WayOptions? options) => way switch
    {
        Way.Rdp => this with { Rdp = (RdpWay?)options },
        Way.Vnc => this with { Vnc = (VncWay?)options },
        _ => this with { Ssh = (SshWay?)options },
    };

    public static WayOptions NewOptions(Way way) => way switch { Way.Rdp => new RdpWay(), Way.Vnc => new VncWay(), _ => new SshWay() };

    public static int DefaultPort(Way way) => way switch { Way.Rdp => 3389, Way.Vnc => 5900, _ => 22 };
}

public abstract record WayOptions
{
    public int Port { get; init; }

    /// <summary>只用于这种方式的账户；null 表示用设备的。</summary>
    public Guid? AccountId { get; init; }

    /// <summary>没有保存账户时，上次填的用户名和域。</summary>
    public string Username { get; init; } = "";
    public string Domain { get; init; } = "";
}

/// <summary>看得到画面的两种方式共有的设置。</summary>
public abstract record ScreenWay : WayOptions
{
    public bool SyncClipboard { get; init; } = true;

    /// <summary>只看不操作：不发送鼠标、键盘和剪贴板。</summary>
    public bool ViewOnly { get; init; }

    /// <summary>画面按原始大小显示，放不下时随鼠标移动；false 表示缩放到窗口大小。</summary>
    public bool ActualSize { get; init; }

    /// <summary>在 Mac 上把 Command 键当作 Ctrl 发送。</summary>
    public bool CommandAsControl { get; init; }

    /// <summary>用 16 位色换取流畅。</summary>
    public bool FewerColors { get; init; }
}

public sealed record RdpWay : ScreenWay
{
    public RdpWay() => Port = Device.DefaultPort(Way.Rdp);

    public SoundPlace Sound { get; init; }

    /// <summary>把本机麦克风提供给远端。</summary>
    public bool UseMicrophone { get; init; }

    /// <summary>复制粘贴文件。开启后远端能读取本机剪贴板里的文件，所以默认关闭。</summary>
    public bool TransferFiles { get; init; }

    /// <summary>提供给远端读写的本机文件夹；空表示不共享。</summary>
    public string SharedFolder { get; init; } = "";

    /// <summary>远端使用的键盘布局（Windows 的编号）；0 表示由远端决定。</summary>
    public uint KeyboardLayout { get; init; }

    /// <summary>桌面尺寸（像素）；0 表示跟随窗口。</summary>
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>远端界面放大的百分比；0 表示和本机屏幕一样。</summary>
    public int Scale { get; init; }
    public DesktopEffects Effects { get; init; }

    /// <summary>Kerberos 域控制器地址；空表示用 NTLM 登录。</summary>
    public string KerberosKdc { get; init; } = "";
}

public sealed record VncWay : ScreenWay
{
    public VncWay() => Port = Device.DefaultPort(Way.Vnc);

    public PictureQuality Quality { get; init; }

    /// <summary>让远端桌面跟随窗口改变尺寸。会影响正在看同一桌面的其他人，所以默认关闭。</summary>
    public bool ResizeRemote { get; init; }

    /// <summary>连上时断开正在看同一桌面的其他人。</summary>
    public bool IsExclusive { get; init; }

    /// <summary>服务器不支持加密时拒绝连接。</summary>
    public bool RequireEncryption { get; init; }
}

public sealed record SshWay : WayOptions
{
    public SshWay() => Port = Device.DefaultPort(Way.Shell);

    /// <summary>登录后打开的端口转发。</summary>
    public List<PortForward> Forwards { get; init; } = [];

    /// <summary>让服务器上的程序使用本机 ssh-agent 里的密钥。服务器的管理员也能借用，所以默认关闭。</summary>
    public bool ForwardAgent { get; init; }

    /// <summary>压缩传输内容。网络慢、输出多的文字时有用，局域网里反而更慢。</summary>
    public bool Compress { get; init; }

    /// <summary>登录后自动输入的命令。</summary>
    public string StartCommand { get; init; } = "";

    /// <summary>登录时设置的环境变量，多个“名称=值”用分号隔开。服务器只接受它允许的名称。</summary>
    public string Environment { get; init; } = "";

    /// <summary>隔多少秒发一次保活；0 表示默认的间隔。</summary>
    public int KeepAliveSeconds { get; init; }
    public ProxyKind Proxy { get; init; }
    public string ProxyHost { get; init; } = "";
    public int ProxyPort { get; init; }

    /// <summary>把命令行的输出记录到这个文件夹；空表示不记录。</summary>
    public string LogFolder { get; init; } = "";
}

/// <summary>登录用的账户，可以给几台设备共用。密码或密钥的口令另外保存，见 <see cref="PasswordStore"/>。</summary>
public sealed record Account
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Username { get; init; } = "";
    public string Domain { get; init; } = "";

    /// <summary>SSH 私钥文件的位置，可以用 ~ 开头；空表示用密码登录。</summary>
    public string KeyFile { get; init; } = "";

    public string Login => Domain.Length > 0 ? $"{Domain}\\{Username}" : Username;
    public string DisplayName => Name.Length > 0 ? Name : Login.Length > 0 ? Login : "没有名字的账户";
}

/// <summary>一个“现场”：几台设备怎样摆在一起，点一下全部打开。</summary>
public sealed record Scene
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public SceneNode Layout { get; init; } = new();
}

/// <summary>现场里的一格，或左右、上下两半。</summary>
public sealed record SceneNode
{
    public Guid DeviceId { get; init; }
    public Way Way { get; init; }

    /// <summary>两半左右并排，否则上下。</summary>
    public bool IsVertical { get; init; }
    public double Ratio { get; init; } = 0.5;
    public SceneNode? First { get; init; }
    public SceneNode? Second { get; init; }

    /// <summary>各个格子，从左到右、从上到下。</summary>
    public List<SceneNode> Leaves => First is null || Second is null ? [this] : [.. First.Leaves, .. Second.Leaves];
}
