using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Renci.SshNet;

namespace RemoteOne.Core.Ssh;

/// <summary>
/// 让系统尽快发现连接已经断了。SSH.NET 的保活只发不等回答，网络彻底不通时要等系统放弃重发，可能十几分钟；
/// 它又没有公开自己的套接字，所以在这里取出来设置。
/// </summary>
internal static class SshSocket
{
    /// <summary>对方这么久没有任何回应就算断开。</summary>
    internal static readonly TimeSpan DeadAfter = TimeSpan.FromSeconds(30);

    const int ProbeAfter = 15, ProbeInterval = 5, Probes = 3;

    public static void DetectDeadPeer(BaseClient client)
    {
        if (Find(client) is not { } socket) return;
        try
        {
            // 没有数据在路上时靠探测，有数据没被确认时靠重发的时限
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, ProbeAfter);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, ProbeInterval);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, Probes);
            int seconds = (int)DeadAfter.TotalSeconds;
            const int tcp = 6;
            if (OperatingSystem.IsMacOS()) socket.SetRawSocketOption(tcp, 0x80, BitConverter.GetBytes(seconds)); // TCP_RXT_CONNDROPTIME
            else if (OperatingSystem.IsLinux()) socket.SetRawSocketOption(tcp, 18, BitConverter.GetBytes(seconds * 1000)); // TCP_USER_TIMEOUT
            else if (OperatingSystem.IsWindows()) socket.SetRawSocketOption(tcp, 5, BitConverter.GetBytes(seconds)); // TCP_MAXRT
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { } // 只是发现得慢一些，不影响使用
    }

    internal static Socket? Find(BaseClient client) => GetSession(client) is { } session ? GetSocket(session) : null;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Session")]
    [return: UnsafeAccessorType("Renci.SshNet.ISession, Renci.SshNet")]
    static extern object? GetSession(BaseClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_socket")]
    static extern ref Socket? GetSocket([UnsafeAccessorType("Renci.SshNet.Session, Renci.SshNet")] object session);
}
