using System.Buffers.Binary;
using System.Text;
using RemoteOne.Core.Rdp;

namespace RemoteOne.Tests;

public sealed class FileOfferTests
{
    static byte[] Format(uint id, string name) => [.. BitConverter.GetBytes(id), .. Encoding.Unicode.GetBytes(name + "\0")];

    /// <summary>剪贴板通道上的一个完整报文，长度字段各层都要一致。</summary>
    static byte[] Frame(ushort type, byte[] data)
    {
        byte[] body = [.. BitConverter.GetBytes(8 + data.Length), .. BitConverter.GetBytes(0x13u), .. BitConverter.GetBytes(type), 0, 0, .. BitConverter.GetBytes(data.Length), .. data];
        byte[] length = body.Length < 0x80 ? [(byte)body.Length] : [(byte)(0x80 | body.Length >> 8), (byte)body.Length];
        byte[] mcs = [2, 0xF0, 0x80, 0x64, 0, 6, 3, 0xEE, 0x70, .. length, .. body];
        int total = 4 + mcs.Length;
        return [3, 0, (byte)(total >> 8), (byte)total, .. mcs];
    }

    [Fact]
    public void File_lists_also_offer_the_contents()
    {
        byte[] list = Format(0xC0FE, "FileGroupDescriptorW"), effect = Format(0xC0FD, "Preferred DropEffect"), contents = Format(0xC0FC, "FileContents");
        byte[] unlock = Frame(11, [1, 0, 0, 0]);
        Assert.Equal([.. unlock, .. Frame(2, [.. list, .. effect, .. contents])], FileOffer.AddContents([.. unlock, .. Frame(2, [.. list, .. effect])])); // 长度从 1 字节变成 2 字节
        Assert.Equal(Frame(2, [.. list, .. contents]), FileOffer.AddContents(Frame(2, list)));
    }

    [Fact]
    public void Other_messages_are_left_alone()
    {
        byte[][] frames = [[], [1, 2, 3], Frame(2, Format(13, "")), Frame(5, Format(0xC0FE, "FileGroupDescriptorW")),
            Frame(2, [.. Format(0xC0FE, "FileGroupDescriptorW"), .. Format(1, "FileContents")]), Frame(2, Format(0xC0FE, "FileGroupDescriptorW"))[..^1]];
        foreach (var frame in frames) Assert.Equal(frame, FileOffer.AddContents(frame));
    }
}
