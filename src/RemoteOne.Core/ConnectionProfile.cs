namespace RemoteOne.Core;

public enum RemoteProtocol { Rdp, Vnc }

/// <summary>一条保存的连接。密码不在这里，也不会写入磁盘。</summary>
public sealed record ConnectionProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";

    /// <summary>列表里的分组，空表示没有分组。</summary>
    public string Group { get; init; } = "";
    public RemoteProtocol Protocol { get; init; }
    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string Username { get; init; } = "";
    public string Domain { get; init; } = "";

    /// <summary>使用的 <see cref="SavedCredential"/>；null 表示每次询问密码。</summary>
    public Guid? CredentialId { get; init; }
    public bool SyncClipboard { get; init; } = true;

    /// <summary>在本机播放远端的声音，只用于 RDP。</summary>
    public bool PlayAudio { get; init; } = true;

    public string DisplayName => Name.Length > 0 ? Name : Host;

    public static int DefaultPort(RemoteProtocol protocol) => protocol == RemoteProtocol.Rdp ? 3389 : 5900;
}
