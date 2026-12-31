using RemoteOne.Core.Rdp;

namespace RemoteOne.Tests;

public sealed class ClipboardHandshakeTests
{
    static byte[] FromServer(byte type, byte dataLength, int padding = 0) =>
        [3, 0, 0, (byte)(30 + padding), 2, 0xF0, 0x80, 0x68, 0, 1, 3, 0xEE, 0x70, (byte)(16 + padding),
            8, 0, 0, 0, 3, 0, 0, 0, type, 0, 0, 0, dataLength, 0, 0, 0, .. new byte[padding]];

    [Fact]
    public void Finds_the_channel_of_the_ready_message()
    {
        Assert.Equal((ushort)1006, ClipboardHandshake.ChannelOf(FromServer(1, 0)));
        Assert.Equal((ushort)1006, ClipboardHandshake.ChannelOf(FromServer(1, 0, padding: 4)));
        foreach (byte[] other in (byte[][])[FromServer(3, 0), FromServer(1, 4), FromServer(1, 0)[..^1], [], [0, 5, 1, 2, 3]])
            Assert.Null(ClipboardHandshake.ChannelOf(other));
    }

    [Fact]
    public void Empty_offer_announces_capabilities_and_no_formats() => Assert.Equal(
    [
        3, 0, 0, 46, 2, 0xF0, 0x80, 0x64, 0, 6, 3, 0xEE, 0x70, 32, 24, 0, 0, 0, 0x13, 0, 0, 0,
        7, 0, 0, 0, 16, 0, 0, 0, 1, 0, 0, 0, 1, 0, 12, 0, 2, 0, 0, 0, 0x3E, 0, 0, 0,
        3, 0, 0, 30, 2, 0xF0, 0x80, 0x64, 0, 6, 3, 0xEE, 0x70, 16, 8, 0, 0, 0, 0x13, 0, 0, 0,
        2, 0, 0, 0, 0, 0, 0, 0,
    ], ClipboardHandshake.EmptyOffer(1007, 1006));
}
