using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace RemoteOne.Core.Vnc;

/// <summary>
/// VNC 扩展剪贴板消息的内容部分（只处理文本）。标准的剪贴板消息只能传 Latin-1，中文要靠这个扩展。
/// </summary>
internal static class ExtendedClipboard
{
    public const uint Text = 1, Caps = 1 << 24, Request = 1 << 25, Peek = 1 << 26, Notify = 1 << 27, Provide = 1 << 28;

    public static byte[] Header(uint flags)
    {
        var body = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(body, flags);
        return body;
    }

    /// <summary>声明能力。主动推送的上限填 0，让对方总是先通知、由我们来取。</summary>
    public static byte[] ClientCaps() => [.. Header(Caps | Request | Peek | Notify | Provide | Text), 0, 0, 0, 0];

    public static byte[] ProvideText(string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\r\n") + "\0");
        using var output = new MemoryStream();
        output.Write(Header(Provide | Text));
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(Header((uint)data.Length));
            zlib.Write(data);
        }
        return output.ToArray();
    }

    /// <summary>解出 provide 消息里的文本；内容损坏或超过上限时返回 null，不影响会话。</summary>
    public static string? ReadProvidedText(byte[] body, int maxBytes)
    {
        try
        {
            using var zlib = new ZLibStream(new MemoryStream(body, 4, body.Length - 4), CompressionMode.Decompress);
            var header = new byte[4];
            zlib.ReadExactly(header);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (length > maxBytes) return null;
            var data = new byte[length];
            zlib.ReadExactly(data);
            return Encoding.UTF8.GetString(data).TrimEnd('\0');
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { return null; }
    }
}
