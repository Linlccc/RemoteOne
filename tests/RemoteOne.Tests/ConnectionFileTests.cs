using System.Net;
using System.Net.Sockets;
using System.Text;
using RemoteOne.Core;
using RemoteOne.Core.Rdp;

namespace RemoteOne.Tests;

public sealed class ConnectionFileTests
{
    [Fact]
    public void Rdp_file_round_trips()
    {
        var profile = new ConnectionProfile
        {
            Host = "fe80::1", Port = 3390, Username = "someone", Domain = "corp", PlayAudio = false, SyncClipboard = false, DesktopWidth = 1600, DesktopHeight = 900,
        };
        var read = ConnectionFiles.Read("office.rdp", ConnectionFiles.ToRdp(profile)).Single();
        Assert.Equal(profile with { Id = read.Id, Name = "office" }, read);
    }

    [Theory]
    [InlineData("pc", "pc", 3389)]
    [InlineData("pc:3390", "pc", 3390)]
    [InlineData("[fe80::1]:3390", "fe80::1", 3390)]
    [InlineData("fe80::1", "fe80::1", 3389)]
    public void Reads_addresses_written_by_other_clients(string address, string host, int port)
    {
        // 微软客户端总会写桌面尺寸，不代表用户要固定尺寸；麦克风不因为文件里写了就打开
        var read = ConnectionFiles.Read("x.rdp", Encoding.UTF8.GetBytes(
            $"full address:s:{address}\nusername:s:CORP\\someone\ndesktopwidth:i:1920\ndesktopheight:i:1080\naudiocapturemode:i:1\n")).Single();
        Assert.Equal((host, port, "CORP", "someone", 0, false), (read.Host, read.Port, read.Domain, read.Username, read.DesktopWidth, read.UseMicrophone));
    }

    [Theory]
    [InlineData("x.rdp", "username:s:me")]
    [InlineData("x.rdp", "full address:s:pc:99999")]
    [InlineData("x.json", "{")]
    [InlineData("x.json", "[{\"Host\":\"\",\"Port\":1}]")]
    [InlineData("x.json", "[null]")]
    public void Rejects_broken_files(string name, string content) =>
        Assert.Throws<RemoteSessionException>(() => ConnectionFiles.Read(name, Encoding.UTF8.GetBytes(content)));

    [Fact]
    public void Json_leaves_out_credentials_and_risky_permissions()
    {
        var profile = new ConnectionProfile { Host = "pc", Port = 3389, CredentialId = Guid.NewGuid(), UseMicrophone = true, TransferFiles = true, ViewOnly = true };
        var read = ConnectionFiles.Read("all.json", ConnectionFiles.ToJson([profile])).Single();
        Assert.Equal(profile with { CredentialId = null, UseMicrophone = false, TransferFiles = false }, read);
    }

    [Fact]
    public void Wake_packet_repeats_the_address()
    {
        byte[] packet = WakeOnLan.BuildPacket("01-23-45-67-89-ab");
        Assert.Equal(102, packet.Length);
        Assert.All(packet[..6], b => Assert.Equal(0xff, b));
        Assert.Equal(Convert.FromHexString("0123456789AB"), packet[96..]);
        Assert.True(WakeOnLan.IsValid("0123456789ab"));
        Assert.False(WakeOnLan.IsValid("01:23:45:67:89"));
        Assert.False(WakeOnLan.IsValid("01:23:45:67:89:zz"));
    }

    [Fact]
    public async Task Kerberos_messages_keep_their_length_prefix()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var kdc = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var request = new byte[6];
            await client.GetStream().ReadExactlyAsync(request);
            await client.GetStream().WriteAsync(new byte[] { 0, 0, 0, 3, 7, 8, 9 });
            return request;
        });
        var address = KerberosClient.ParseAddress($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        Assert.Equal(new byte[] { 0, 0, 0, 3, 7, 8, 9 }, await KerberosClient.SendAsync(address, [0, 0, 0, 2, 1, 2], default));
        Assert.Equal(new byte[] { 0, 0, 0, 2, 1, 2 }, await kdc);
        Assert.Equal(88, KerberosClient.ParseAddress("dc.example.com").Port);
        Assert.Throws<RemoteSessionException>(() => KerberosClient.ParseAddress("dc/path"));
    }

    [Fact]
    public void Command_becomes_control()
    {
        Assert.Equal(new KeyInput("ControlLeft", "Control", true), RemoteScreen.CommandToControl(new("MetaLeft", "Meta", true)));
        Assert.Equal(new KeyInput("KeyC", "c", true), RemoteScreen.CommandToControl(new("KeyC", "c", true)));
    }
}
