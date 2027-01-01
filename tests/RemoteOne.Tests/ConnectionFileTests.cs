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
        var read = ConnectionFiles.Read("office.rdp", ConnectionFiles.ToRdp(profile)).Connections.Single();
        Assert.Equivalent(profile with { Id = read.Id, Name = "office" }, read, strict: true);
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
            $"full address:s:{address}\nusername:s:CORP\\someone\ndesktopwidth:i:1920\ndesktopheight:i:1080\naudiocapturemode:i:1\n")).Connections.Single();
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

    [Theory]
    [InlineData("x.json", "{\"Version\":2,\"Connections\":[]}")]
    [InlineData("x.json", "{\"EncryptedVersion\":1}")]
    public void Rejects_unknown_packages(string name, string content) =>
        Assert.Throws<RemoteSessionException>(() => ConnectionFiles.Read(name, Encoding.UTF8.GetBytes(content), "password"));

    static readonly SavedCredential s_credential = new() { Name = "office", Username = "someone" };
    static readonly ConnectionProfile s_profile = new() { Host = "pc.example", Port = 3389, CredentialId = s_credential.Id, UseMicrophone = true, TransferFiles = true, ViewOnly = true };

    [Fact]
    public void Json_keeps_the_credential_link_but_not_risky_permissions()
    {
        var read = ConnectionFiles.Read("all.json", ConnectionFiles.ToJson(new() { Connections = [s_profile], Credentials = [s_credential] }));
        Assert.Equivalent(s_profile with { UseMicrophone = false, TransferFiles = false }, read.Connections.Single(), strict: true);
        Assert.Equal(s_credential, read.Credentials.Single());
        Assert.Null(read.Passwords);
    }

    [Fact]
    public void Json_shows_text_as_is()
    {
        const string name = "办公室　电脑 🖥️ é <a+b>&'";
        string json = Encoding.UTF8.GetString(ConnectionFiles.ToJson(new() { Connections = [s_profile with { Name = name }] }));
        Assert.Contains(name, json);
        Assert.DoesNotContain("\\u", json);
    }

    [Fact]
    public void Json_stays_valid_with_special_characters()
    {
        Assert.Equal("引号\"反斜杠\\换行\n控制\u0001🖥️", NameAfterExport("引号\"反斜杠\\换行\n控制\u0001🖥️"));
        Assert.Equal("不成对\ufffd的", NameAfterExport("不成对\ud83d的"));

        static string NameAfterExport(string name) =>
            ConnectionFiles.Read("a.json", ConnectionFiles.ToJson(new() { Connections = [s_profile with { Name = name }] })).Connections.Single().Name;
    }

    [Fact]
    public void Reads_the_plain_list_written_by_earlier_versions() =>
        Assert.Equal("pc", ConnectionFiles.Read("old.json", """[{"Host":"pc","Port":3389}]"""u8.ToArray()).Connections.Single().Host);

    [Fact]
    public void Encryption_hides_everything_and_is_optional()
    {
        var package = new ExportPackage { Connections = [s_profile], Credentials = [s_credential], Passwords = new() { [s_credential.Id] = "hunter2" } };
        Assert.Equal("hunter2", ConnectionFiles.Read("a.json", ConnectionFiles.ToJson(package)).Passwords![s_credential.Id]);
        byte[] file = ConnectionFiles.ToJson(package, "file password");
        string text = Encoding.UTF8.GetString(file);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("pc.example", text);
        Assert.Equal("hunter2", ConnectionFiles.Read("a.json", file, "file password").Passwords![s_credential.Id]);
        Assert.Throws<FilePasswordException>(() => ConnectionFiles.Read("a.json", file));
        Assert.Throws<FilePasswordException>(() => ConnectionFiles.Read("a.json", file, "wrong password"));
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
