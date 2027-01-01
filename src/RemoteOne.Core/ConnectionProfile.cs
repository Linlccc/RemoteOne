namespace RemoteOne.Core;

public enum RemoteProtocol { Rdp, Vnc, Ssh }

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

    public bool SyncClipboard { get; init; } = true;

    /// <summary>在本机播放远端的声音，只用于 RDP。</summary>
    public bool PlayAudio { get; init; } = true;

    /// <summary>复制粘贴文件，只用于 RDP。开启后远端能读取本机剪贴板里的文件，所以默认关闭。</summary>
    public bool TransferFiles { get; init; }

    /// <summary>把本机麦克风提供给远端，只用于 RDP。</summary>
    public bool UseMicrophone { get; init; }

    /// <summary>RDP 的桌面尺寸（像素）；0 表示跟随窗口。</summary>
    public int DesktopWidth { get; init; }
    public int DesktopHeight { get; init; }

    /// <summary>关掉远端的壁纸、动画等效果，只用于 RDP。</summary>
    public bool LowBandwidth { get; init; }

    /// <summary>Kerberos 域控制器地址，只用于 RDP；空表示用 NTLM 登录。</summary>
    public string KerberosKdc { get; init; } = "";

    /// <summary>让远端桌面跟随窗口改变尺寸，只用于 VNC。会影响正在看同一桌面的其他人，所以默认关闭。</summary>
    public bool ResizeRemote { get; init; }

    /// <summary>用 16 位色换取流畅，只用于 VNC。</summary>
    public bool PreferSmoothness { get; init; }

    /// <summary>服务器不支持加密时拒绝连接，只用于 VNC。</summary>
    public bool RequireEncryption { get; init; }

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
