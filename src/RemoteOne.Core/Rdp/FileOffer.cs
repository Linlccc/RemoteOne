using System.Buffers.Binary;
using System.Text;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// IronRDP 通告本机文件时只列出 FileGroupDescriptorW（文件列表），没有列出 FileContents（文件内容）。
/// Windows 的桌面和资源管理器不在意，但有的程序（如 rustyfiles）看到两种都有才允许粘贴，所以在发送前补上。
/// </summary>
internal static class FileOffer
{
    const int TpktHeader = 4, X224Header = 3, ChannelHeader = 8, ClipboardHeader = 8;
    const int MaxChunk = 1600; // 虚拟通道默认的分块大小，超过就要拆开
    const uint SingleChunk = 0x3, Compressed = 0x0020_0000; // CHANNEL_FLAG_FIRST | LAST，PACKET_COMPRESSED
    const ushort FormatList = 2;
    const uint FormatId = 0xC0FC; // 自定义格式的编号由发送方任意指定，IronRDP 用了 0xC0FE 和 0xC0FD

    static readonly byte[] s_list = Encoding.Unicode.GetBytes("FileGroupDescriptorW\0"), s_contents = Encoding.Unicode.GetBytes("FileContents\0");

    /// <param name="frames">要发送的一个或几个完整的 TPKT 报文；不认识的原样返回。</param>
    public static byte[] AddContents(byte[] frames)
    {
        var result = new MemoryStream(frames.Length + 64);
        for (var rest = frames.AsSpan(); rest.Length > 0;)
        {
            int length = rest.Length >= TpktHeader && rest[0] == 3 ? BinaryPrimitives.ReadUInt16BigEndian(rest[2..]) : 0;
            if (length < TpktHeader || length > rest.Length) return frames;
            result.Write(Rewrite(rest[..length]));
            rest = rest[length..];
        }
        return result.ToArray();
    }

    static ReadOnlySpan<byte> Rewrite(ReadOnlySpan<byte> frame)
    {
        // MCS 的 SendDataRequest：类型 1 字节、发起者 2 字节、通道 2 字节、优先级 1 字节，然后是 1 或 2 字节的长度
        const int LengthAt = TpktHeader + X224Header + 6;
        if (frame.Length < LengthAt + 2 || frame[TpktHeader + X224Header] != 0x64) return frame;
        int body = LengthAt + ((frame[LengthAt] & 0x80) != 0 ? 2 : 1);
        if (frame.Length < body + ChannelHeader + ClipboardHeader) return frame;
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(frame[(body + 4)..]);
        var message = frame[(body + ChannelHeader)..];
        var formats = message[ClipboardHeader..];
        if ((flags & SingleChunk) != SingleChunk || (flags & Compressed) != 0
            || BinaryPrimitives.ReadUInt16LittleEndian(message) != FormatList || BinaryPrimitives.ReadUInt32LittleEndian(message[4..]) != formats.Length
            || formats.IndexOf(s_list) < 0 || formats.IndexOf(s_contents) >= 0)
            return frame;
        int messageLength = message.Length + 4 + s_contents.Length;
        if (messageLength > MaxChunk) return frame;

        int size = ChannelHeader + messageLength, newBody = LengthAt + (size < 0x80 ? 1 : 2);
        var next = new byte[newBody + size];
        frame[..LengthAt].CopyTo(next);
        BinaryPrimitives.WriteUInt16BigEndian(next.AsSpan(2), (ushort)next.Length);
        if (size < 0x80) next[LengthAt] = (byte)size;
        else BinaryPrimitives.WriteUInt16BigEndian(next.AsSpan(LengthAt), (ushort)(0x8000 | size));
        BinaryPrimitives.WriteInt32LittleEndian(next.AsSpan(newBody), messageLength);
        BinaryPrimitives.WriteUInt32LittleEndian(next.AsSpan(newBody + 4), flags);
        var clipboard = next.AsSpan(newBody + ChannelHeader);
        message.CopyTo(clipboard);
        BinaryPrimitives.WriteInt32LittleEndian(clipboard[4..], messageLength - ClipboardHeader);
        BinaryPrimitives.WriteUInt32LittleEndian(clipboard[message.Length..], FormatId);
        s_contents.CopyTo(clipboard[(message.Length + 4)..]);
        return next;
    }
}
