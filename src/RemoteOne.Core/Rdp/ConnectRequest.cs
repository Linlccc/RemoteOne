using System.Buffers.Binary;
using System.Text;

namespace RemoteOne.Core.Rdp;

/// <summary>IronRDP 的 .NET 接口没有提供的几项连接设置，在它写好的报文发出去之前改。</summary>
internal static class ConnectRequest
{
    const int TpktLength = 4, X224Length = 7;

    /// <summary>
    /// 在 MCS Connect Initial 里声明支持图形管线（MS-RDPBCGR 2.2.1.3.2 的 earlyCapabilityFlags）。
    /// 不是这种报文时返回 false。
    /// </summary>
    public static bool AddGraphicsPipeline(Span<byte> frame)
    {
        const byte Flag = 0x01; // 0x0100 的高字节
        var core = CoreData(frame);
        if (core.IsEmpty) return false;
        core[FlagsAt + 1] |= Flag;
        return true;
    }

    /// <summary>
    /// 要求用 16 位色：MCS Connect Initial 里的 highColorDepth 和 earlyCapabilityFlags，以及 Confirm Active 里位图能力的 preferredBitsPerPixel，
    /// 三处要一致。其他报文不变。
    /// </summary>
    public static void UseHighColor(Span<byte> frame)
    {
        const int DepthAt = 140;
        const byte Want32 = 0x02;
        const byte Depth = 16;
        var core = CoreData(frame);
        if (!core.IsEmpty)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(core[DepthAt..], Depth);
            core[FlagsAt] &= unchecked((byte)~Want32);
            return;
        }
        // 位图能力：类型 2，长度 28，32 位色，后面三项固定为 1
        int bitmap = frame.IndexOf((ReadOnlySpan<byte>)[2, 0, 28, 0, 32, 0, 1, 0, 1, 0, 1, 0]);
        if (bitmap >= 0) frame[bitmap + 4] = Depth;
    }

    const int FlagsAt = 144; // earlyCapabilityFlags 离核心数据块开头的距离

    /// <summary>MCS Connect Initial 里的核心数据块；不是这种报文时为空。</summary>
    static Span<byte> CoreData(Span<byte> frame)
    {
        int key = frame.IndexOf("Duca"u8); // 客户端数据的标识，后面是 2 字节长度，接着就是核心数据块
        if (key < 0) return [];
        var core = frame[(key + 6)..];
        return core.Length < FlagsAt + 2 || BinaryPrimitives.ReadUInt16LittleEndian(core) != 0xC001 || BinaryPrimitives.ReadUInt16LittleEndian(core[2..]) < FlagsAt + 2 ? [] : core;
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
