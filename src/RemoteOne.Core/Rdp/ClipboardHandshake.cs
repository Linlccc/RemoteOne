using System.Buffers.Binary;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// 连接时服务器要等我们通告一次剪贴板，双方的剪贴板才开始工作。
/// 如果这时本机剪贴板里是文件，IronRDP 会拒绝通告，这次会话的剪贴板就一直不能用；
/// 所以由我们先发一条空的通告，等剪贴板就绪后再通告文件。
/// </summary>
internal static class ClipboardHandshake
{
    const int Headers = 7; // TPKT 4 字节，X.224 3 字节
    const ushort MonitorReady = 1, FormatList = 2, Capabilities = 7;
    const uint WholeMessage = 0x3, Compressed = 0x0020_0000, ShowProtocol = 0x10;
    const ushort FirstUserChannel = 1001; // MCS 里的用户编号从 1001 算起

    /// <summary>服务器的剪贴板就绪报文（CLIPRDR Monitor Ready）从哪个通道来；不是这种报文时返回 null。</summary>
    public static ushort? ChannelOf(ReadOnlySpan<byte> frame)
    {
        // MCS SendDataIndication：类型 1 字节、发起者 2 字节、通道 2 字节、优先级 1 字节、长度 1 或 2 字节，然后是通道头 8 字节
        const int LengthAt = Headers + 6;
        if (frame.Length <= LengthAt || frame[0] != 3 || frame[Headers] != 0x68) return null;
        int body = LengthAt + ((frame[LengthAt] & 0x80) != 0 ? 2 : 1);
        if (frame.Length - body is < 16 or > 20) return null; // 有的服务器会在末尾多填 4 字节
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(frame[(body + 4)..]);
        var message = frame[(body + 8)..];
        bool ready = (flags & WholeMessage) == WholeMessage && (flags & Compressed) == 0
            && BinaryPrimitives.ReadUInt16LittleEndian(message) == MonitorReady && BinaryPrimitives.ReadUInt32LittleEndian(message[4..]) == 0;
        return ready ? BinaryPrimitives.ReadUInt16BigEndian(frame[(Headers + 3)..]) : null;
    }

    /// <summary>我们支持的功能，加一条空的剪贴板通告。</summary>
    public static byte[] EmptyOffer(ushort userChannel, ushort channel) =>
    [
        // 1 组能力：通用能力，12 字节，版本 2；长格式名、文件流、不带路径、可锁定、大文件，与 IronRDP 声明的一致
        .. Frame(userChannel, channel, Capabilities, [1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 0x3E, 0, 0, 0]),
        .. Frame(userChannel, channel, FormatList, []),
    ];

    static byte[] Frame(ushort userChannel, ushort channel, ushort type, ReadOnlySpan<byte> data)
    {
        int message = 8 + data.Length, body = 8 + message; // 都不到 128 字节，长度只占 1 字节
        var frame = new byte[Headers + 7 + body];
        frame[0] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)frame.Length);
        ReadOnlySpan<byte> x224AndMcs = [2, 0xF0, 0x80, 0x64];
        x224AndMcs.CopyTo(frame.AsSpan(4));
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(8), (ushort)(userChannel - FirstUserChannel));
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(10), channel);
        frame[12] = 0x70;
        frame[13] = (byte)body;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(14), message);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(18), WholeMessage | ShowProtocol);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(22), type);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(26), data.Length);
        data.CopyTo(frame.AsSpan(30));
        return frame;
    }
}
