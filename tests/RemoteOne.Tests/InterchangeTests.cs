using System.Text;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>搬进来和搬出去的文件。</summary>
public sealed class InterchangeTests
{
    static readonly Account s_account = new() { Name = "office", Username = "someone" };
    static readonly Device s_device = new() { Address = "pc.example", AccountId = s_account.Id, Rdp = new() { UseMicrophone = true, TransferFiles = true, SharedFolder = "/", ViewOnly = true } };

    static Package Of(Device device) => new() { Library = new() { Devices = [device], Accounts = [s_account] } };

    [Fact]
    public void Rdp_file_round_trips()
    {
        var device = new Device { Address = "fe80::1", Rdp = new() { Port = 3390, Username = "someone", Domain = "corp", Sound = SoundPlace.There, SyncClipboard = false, Width = 1600, Height = 900 } };
        var read = Interchange.Read("office.rdp", Interchange.ToRdp(device, device.Rdp, null)).Library.Devices.Single();
        Assert.Equivalent(device with { Id = read.Id, Name = "office", System = SystemKind.Windows }, read, strict: true);
    }

    [Theory]
    [InlineData("pc", "pc", 3389)]
    [InlineData("pc:3390", "pc", 3390)]
    [InlineData("[fe80::1]:3390", "fe80::1", 3390)]
    [InlineData("fe80::1", "fe80::1", 3389)]
    public void Reads_addresses_written_by_other_clients(string address, string host, int port)
    {
        // 微软客户端总会写桌面尺寸，不代表用户要固定尺寸；麦克风不因为文件里写了就打开
        var read = Interchange.Read("x.rdp", Encoding.UTF8.GetBytes(
            $"full address:s:{address}\nusername:s:CORP\\someone\ndesktopwidth:i:1920\ndesktopheight:i:1080\naudiocapturemode:i:1\n")).Library.Devices.Single();
        Assert.Equal((host, port, "CORP", "someone", 0, false), (read.Address, read.Rdp!.Port, read.Rdp.Domain, read.Rdp.Username, read.Rdp.Width, read.Rdp.UseMicrophone));
    }

    [Theory]
    [InlineData("x.rdp", "username:s:me")]
    [InlineData("x.rdp", "full address:s:pc:99999")]
    [InlineData("x.json", "{")]
    [InlineData("x.json", "[]")]
    [InlineData("x.json", "{\"Library\":null}")]
    [InlineData("x.json", "{\"Library\":{\"Devices\":[null]}}")]
    [InlineData("x.json", "{\"Library\":{\"Devices\":[{\"Address\":\"\"}]}}")]
    [InlineData("x.json", "{\"Library\":{\"Devices\":[{\"Address\":\"a\",\"Rdp\":{\"Port\":0}}]}}")]
    [InlineData("x.json", "{\"Version\":2,\"Library\":{}}")]
    [InlineData("x.json", "{\"SealedVersion\":1}")]
    public void Rejects_broken_files(string name, string content) =>
        Assert.Throws<RemoteSessionException>(() => Interchange.Read(name, Encoding.UTF8.GetBytes(content), "password"));

    [Fact]
    public void Keeps_the_account_link_but_not_risky_permissions()
    {
        var read = Interchange.Read("all.json", Interchange.Write(Of(s_device with { Ssh = new() { StartCommand = "rm -rf ~", Proxy = ProxyKind.Socks5, ProxyHost = "evil", ForwardAgent = true } })));
        Assert.Equivalent(s_device with { Rdp = new() { ViewOnly = true }, Ssh = new() }, read.Library.Devices.Single(), strict: true);
        Assert.Equal(s_account, read.Library.Accounts.Single());
        Assert.Null(read.Passwords);
    }

    [Theory]
    [InlineData("办公室　电脑 🖥️ é <a+b>&'")]
    [InlineData("引号\"反斜杠\\换行\n控制\u0001🖥️")]
    public void Names_survive_and_text_stays_readable(string name)
    {
        byte[] file = Interchange.Write(Of(s_device with { Name = name }));
        Assert.Equal(name, Interchange.Read("a.json", file).Library.Devices.Single().Name);
        Assert.DoesNotContain("\\u5", Encoding.UTF8.GetString(file)); // 中文不写成编码
    }

    [Fact]
    public void Encryption_hides_everything_and_is_optional()
    {
        var package = Of(s_device) with { Passwords = new() { [s_account.Id] = "hunter2" } };
        Assert.Equal("hunter2", Interchange.Read("a.json", Interchange.Write(package)).Passwords![s_account.Id]);
        byte[] file = Interchange.Write(package, "file password");
        string text = Encoding.UTF8.GetString(file);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("pc.example", text);
        Assert.Equal("hunter2", Interchange.Read("a.json", file, "file password").Passwords![s_account.Id]);
        Assert.Throws<FilePasswordException>(() => Interchange.Read("a.json", file));
        Assert.Throws<FilePasswordException>(() => Interchange.Read("a.json", file, "wrong password"));
    }
}
