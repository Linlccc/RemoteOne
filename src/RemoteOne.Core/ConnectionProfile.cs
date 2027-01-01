namespace RemoteOne.Core;

public enum RemoteProtocol { Rdp, Vnc, Ssh }

public enum ProxyKind { None, Socks5, Http }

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

/// <summary>一条保存的连接。密码不在这里，也不会写入磁盘。</summary>
public sealed record ConnectionProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";

    /// <summary>列表里的分组，空表示没有分组。</summary>
    public string Group { get; init; } = "";

    /// <summary>收藏的排在列表最前面。</summary>
    public bool IsFavorite { get; init; }
    public RemoteProtocol Protocol { get; init; }
    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string Username { get; init; } = "";
    public string Domain { get; init; } = "";

    /// <summary>使用的 <see cref="SavedCredential"/>；null 表示每次询问密码。</summary>
    public Guid? CredentialId { get; init; }

    /// <summary>SSH 私钥文件的位置，可以用 ~ 开头；空表示用密码登录。使用凭证时以凭证里的为准。</summary>
    public string KeyFile { get; init; } = "";

    /// <summary>先登录这条 SSH 连接，再由它去连这台；null 表示直接连。对 SSH 来说就是跳板机。</summary>
    public Guid? JumpId { get; init; }

    /// <summary>经这条 SSH 连接传输文件，用于 RDP 和 VNC；null 表示不用。</summary>
    public Guid? FilesId { get; init; }

    /// <summary>登录后打开的端口转发，只用于 SSH。</summary>
    public List<PortForward> Forwards { get; init; } = [];

    /// <summary>让服务器上的程序使用本机 ssh-agent 里的密钥，只用于 SSH。服务器的管理员也能借用，所以默认关闭。</summary>
    public bool ForwardAgent { get; init; }

    /// <summary>压缩传输内容，只用于 SSH。网络慢、输出多的文字时有用，局域网里反而更慢。</summary>
    public bool Compress { get; init; }

    /// <summary>登录后自动输入的命令，只用于 SSH。</summary>
    public string StartCommand { get; init; } = "";

    /// <summary>登录时设置的环境变量，多个“名称=值”用分号隔开，只用于 SSH。服务器只接受它允许的名称。</summary>
    public string Environment { get; init; } = "";

    /// <summary>隔多少秒发一次保活，只用于 SSH；0 表示默认的间隔。</summary>
    public int KeepAliveSeconds { get; init; }

    /// <summary>经代理服务器连接，只用于 SSH。</summary>
    public ProxyKind Proxy { get; init; }
    public string ProxyHost { get; init; } = "";
    public int ProxyPort { get; init; }

    /// <summary>把命令行的输出记录到这个文件夹，只用于 SSH；空表示不记录。</summary>
    public string LogFolder { get; init; } = "";

    public bool SyncClipboard { get; init; } = true;

    /// <summary>在本机播放远端的声音，只用于 RDP。</summary>
    public bool PlayAudio { get; init; } = true;

    /// <summary>不在本机播放时，让声音在远端的电脑上放出来，只用于 RDP。</summary>
    public bool PlayAudioRemotely { get; init; }

    /// <summary>提供给远端读写的本机文件夹，只用于 RDP；空表示不共享。</summary>
    public string SharedFolder { get; init; } = "";

    /// <summary>远端使用的键盘布局（Windows 的编号），只用于 RDP；0 表示由远端决定。</summary>
    public uint KeyboardLayout { get; init; }

    /// <summary>复制粘贴文件，只用于 RDP。开启后远端能读取本机剪贴板里的文件，所以默认关闭。</summary>
    public bool TransferFiles { get; init; }

    /// <summary>把本机麦克风提供给远端，只用于 RDP。</summary>
    public bool UseMicrophone { get; init; }

    /// <summary>RDP 的桌面尺寸（像素）；0 表示跟随窗口。</summary>
    public int DesktopWidth { get; init; }
    public int DesktopHeight { get; init; }

    /// <summary>远端界面放大的百分比，只用于 RDP；0 表示和本机屏幕一样。</summary>
    public int DesktopScale { get; init; }

    /// <summary>关掉远端的壁纸、动画等效果，只用于 RDP。</summary>
    public bool LowBandwidth { get; init; }

    /// <summary>打开远端的全部效果，只用于 RDP。</summary>
    public bool FullEffects { get; init; }

    /// <summary>Kerberos 域控制器地址，只用于 RDP；空表示用 NTLM 登录。</summary>
    public string KerberosKdc { get; init; } = "";

    /// <summary>让远端桌面跟随窗口改变尺寸，只用于 VNC。会影响正在看同一桌面的其他人，所以默认关闭。</summary>
    public bool ResizeRemote { get; init; }

    /// <summary>用 16 位色换取流畅，只用于 VNC。</summary>
    public bool PreferSmoothness { get; init; }

    /// <summary>画面的压缩程度，用于 VNC；RDP 只分两档，<see cref="PictureQuality.Fast"/> 是 16 位色，其余是 32 位色。</summary>
    public PictureQuality Quality { get; init; }

    /// <summary>连上时断开正在看同一桌面的其他人，只用于 VNC。</summary>
    public bool IsExclusive { get; init; }

    /// <summary>服务器不支持加密时拒绝连接，只用于 VNC。</summary>
    public bool RequireEncryption { get; init; }

    /// <summary>画面按原始大小显示，放不下时随鼠标移动；false 表示缩放到窗口大小。用于 RDP 和 VNC。</summary>
    public bool ActualSize { get; init; }

    /// <summary>只看不操作：不发送鼠标、键盘和剪贴板。</summary>
    public bool ViewOnly { get; init; }

    /// <summary>在 Mac 上把 Command 键当作 Ctrl 发送。</summary>
    public bool CommandAsControl { get; init; }

    /// <summary>网络中断后自动重连。</summary>
    public bool AutoReconnect { get; init; } = true;

    /// <summary>用于网络唤醒的网卡地址，空表示不用。</summary>
    public string MacAddress { get; init; } = "";

    public string DisplayName => Name.Length > 0 ? Name : Host;

    public static int DefaultPort(RemoteProtocol protocol) => protocol switch
    {
        RemoteProtocol.Rdp => 3389,
        RemoteProtocol.Vnc => 5900,
        _ => 22,
    };
}
