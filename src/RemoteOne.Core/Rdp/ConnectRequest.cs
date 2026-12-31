using System.Buffers.Binary;
using System.Text;

namespace RemoteOne.Core.Rdp;

/// <summary>IronRDP 的 .NET 接口没有提供的两项连接设置，在它写好的报文发出去之前改。</summary>
internal static class ConnectRequest
{
    const int TpktLength = 4, X224Length = 7;

    /// <summary>
    /// 在 MCS Connect Initial 里声明支持图形管线（MS-RDPBCGR 2.2.1.3.2 的 earlyCapabilityFlags）。
    /// 不是这种报文时返回 false。
    /// </summary>
    public static bool AddGraphicsPipeline(Span<byte> frame)
    {
        const int FlagsAt = 144; // 从核心数据块的开头算起
        const byte Flag = 0x01; // 0x0100 的高字节
        int key = frame.IndexOf("Duca"u8); // 客户端数据的标识，后面是 2 字节长度，接着就是核心数据块
        if (key < 0) return false;
        var core = frame[(key + 6)..];
        if (core.Length < FlagsAt + 2 || BinaryPrimitives.ReadUInt16LittleEndian(core) != 0xC001 || BinaryPrimitives.ReadUInt16LittleEndian(core[2..]) < FlagsAt + 2) return false;
        core[FlagsAt + 1] |= Flag;
        return true;
    }

    /// <summary>把连接请求里的用户名换成服务器重定向时给的路由标记。</summary>
    public static byte[] WithRoutingToken(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> token)
    {
        const int Fixed = TpktLength + X224Length, Negotiation = 8;
        ReadOnlySpan<byte> end = "\r\n"u8;
        if (!token.EndsWith(end)) token = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(token) + "\r\n");
        byte[] request = [.. frame[..Fixed], .. token, .. frame[^Negotiation..]];
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), (ushort)request.Length);
        request[TpktLength] = checked((byte)(request.Length - TpktLength - 1));
        return request;
    }
}
