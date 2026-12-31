namespace RemoteOne.Core;

public enum PortForwardKind
{
    /// <summary>访问本机的端口，由服务器去连目标（ssh -L）。</summary>
    Local,

    /// <summary>访问服务器的端口，由本机去连目标（ssh -R）。</summary>
    Remote,

    /// <summary>在本机开一个 SOCKS 代理，由服务器去连各个目标（ssh -D）。</summary>
    Dynamic,
}

/// <summary>SSH 端口转发。监听的一端只接受来自它自己那台电脑的连接。</summary>
/// <param name="Host">目标地址；<see cref="PortForwardKind.Dynamic"/> 不用。</param>
public sealed record PortForward(PortForwardKind Kind, int ListenPort, string Host = "", int Port = 0)
{
    public bool IsValid => Enum.IsDefined(Kind) && ListenPort is > 0 and <= 65535
        && (Kind == PortForwardKind.Dynamic || (!string.IsNullOrWhiteSpace(Host) && Port is > 0 and <= 65535));

    public override string ToString() => Kind switch
    {
        PortForwardKind.Local => $"本机 {ListenPort} → 服务器 → {Host}:{Port}",
        PortForwardKind.Remote => $"服务器 {ListenPort} → 本机 → {Host}:{Port}",
        _ => $"SOCKS 代理：本机 {ListenPort}",
    };
}
