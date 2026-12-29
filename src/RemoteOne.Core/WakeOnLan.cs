using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RemoteOne.Core;

/// <summary>网络唤醒：在本机所在的每个网段广播“魔术包”。对方要在主板和系统里开启这个功能。</summary>
public static class WakeOnLan
{
    const int Port = 9;

    public static bool IsValid(string mac) => Parse(mac) is not null;

    /// <summary>接受 <c>AA:BB:…</c>、<c>AA-BB-…</c> 和不带分隔符的写法。</summary>
    static byte[]? Parse(string mac)
    {
        string hex = mac.Trim().Replace(":", "").Replace("-", "");
        return hex.Length == 12 && hex.All(char.IsAsciiHexDigit) ? Convert.FromHexString(hex) : null;
    }

    internal static byte[] BuildPacket(string mac)
    {
        byte[] address = Parse(mac) ?? throw new RemoteSessionException("网卡地址应是 12 位十六进制，例如 AA:BB:CC:DD:EE:FF");
        return [.. Enumerable.Repeat((byte)0xff, 6), .. Enumerable.Repeat(address, 16).SelectMany(b => b)];
    }

    public static async Task SendAsync(string mac)
    {
        byte[] packet = BuildPacket(mac);
        int sent = 0;
        // 从每个网卡各发一次：不指定的话只会走默认网卡，可能到不了目标所在的网段
        foreach (var local in LocalAddresses())
        {
            try
            {
                using var client = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
                await client.SendAsync(packet, new IPEndPoint(IPAddress.Broadcast, Port));
                sent++;
            }
            catch (SocketException) { } // 这个网卡不能广播（例如 VPN），试下一个
        }
        if (sent == 0) throw new RemoteSessionException("没有可以发送唤醒消息的网络");
    }

    static IEnumerable<IPAddress> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork);
}
