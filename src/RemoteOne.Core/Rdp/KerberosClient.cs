using System.Buffers.Binary;
using System.Net.Sockets;

namespace RemoteOne.Core.Rdp;

/// <summary>登录过程中与 Kerberos 域控制器（KDC）的 TCP 往返（RFC 4120 7.2.2）：每条消息前有 4 字节大端长度。</summary>
internal static class KerberosClient
{
    const int DefaultPort = 88, MaxReply = 1 << 20;
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>把用户填的“主机”或“主机:端口”变成 KDC 地址。</summary>
    public static Uri ParseAddress(string address) =>
        Uri.TryCreate("tcp://" + address.Trim(), UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.PathAndQuery is "" or "/"
            ? new UriBuilder("tcp", uri.Host, uri.Port < 0 ? DefaultPort : uri.Port).Uri
            : throw new RemoteSessionException("域控制器地址无效");

    /// <summary><paramref name="request"/> 和返回值都带长度前缀。</summary>
    public static async Task<byte[]> SendAsync(Uri kdc, byte[] request, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(kdc.DnsSafeHost, kdc.Port < 0 ? DefaultPort : kdc.Port, limit.Token);
            var stream = client.GetStream();
            await stream.WriteAsync(request, limit.Token);
            var header = new byte[4];
            await stream.ReadExactlyAsync(header, limit.Token);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (length > MaxReply) throw new RemoteSessionException("域控制器的回复过大");
            var reply = new byte[4 + length];
            header.CopyTo(reply, 0);
            await stream.ReadExactlyAsync(reply.AsMemory(4), limit.Token);
            return reply;
        }
        catch (Exception e) when (e is SocketException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new RemoteSessionException($"联系不上域控制器 {kdc.Authority}", e);
        }
    }
}
