using System.Net;
using System.Net.Sockets;
using RemoteOne.Core;
using RemoteOne.Core.Rdp;

namespace RemoteOne.Tests;

public sealed class InputAndStoreTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Releasing_meta_releases_keys_macos_never_reports()
    {
        List<KeyInput> sent = [];
        var keys = new PressedKeys(sent.Add);
        keys.Handle(new("MetaLeft", "Meta", true));
        keys.Handle(new("ShiftLeft", "Shift", true));
        keys.Handle(new("KeyC", "c", true));
        sent.Clear();
        keys.Handle(new("MetaLeft", "Meta", false));
        Assert.Equal([new("KeyC", "c", false), new("MetaLeft", "Meta", false)], sent);
        keys.ReleaseAll();
        Assert.Equal(new("ShiftLeft", "Shift", false), sent[^1]);
    }

    [Fact]
    public void Release_uses_the_key_that_was_pressed()
    {
        List<KeyInput> sent = [];
        var keys = new PressedKeys(sent.Add);
        keys.Handle(new("Digit1", "!", true));
        keys.Handle(new("Digit1", "1", false)); // Shift 先抬起
        Assert.Equal(new("Digit1", "!", false), sent[^1]);
    }

    [Fact]
    public void Stores_sharing_a_file_do_not_break_each_other()
    {
        string path = Path.Combine(_directory, "shared.json");
        Parallel.For(0, 64, i => new CertificateTrustStore(path).Trust($"host{i}:3389", $"fingerprint{i}"));

        var store = new CertificateTrustStore(path);
        Assert.All(Enumerable.Range(0, 64), i => Assert.Equal($"fingerprint{i}", store.Find($"host{i}:3389")));
        Assert.Equal([path], Directory.GetFiles(_directory)); // 没有留下临时文件
    }

    [Fact]
    public void Passwords_are_encrypted_on_disk()
    {
        string path = Path.Combine(_directory, "passwords.json"), keyPath = Path.Combine(_directory, "passwords.key");
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var store = new PasswordStore(path, keyPath);
        Assert.Null(store.Get(first));
        store.Set(first, "密码 hunter2");
        store.Set(second, "");

        var reopened = new PasswordStore(path, keyPath);
        Assert.Equal("密码 hunter2", reopened.Get(first));
        Assert.Equal("", reopened.Get(second));
        Assert.DoesNotContain("hunter2", File.ReadAllText(path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        }

        // 密文挪给另一份凭证用不了
        string text = File.ReadAllText(path);
        File.WriteAllText(path, text.Replace(first.ToString(), Guid.Empty.ToString()));
        Assert.Null(store.Get(Guid.Empty));
        File.WriteAllText(path, text);

        store.Remove(second);
        Assert.Null(store.Get(second));

        // 密钥丢了就当没有保存过，重新填写后恢复正常
        File.Delete(keyPath);
        Assert.Null(store.Get(first));
        store.Set(first, "new");
        Assert.Equal("new", store.Get(first));
        File.WriteAllText(path, "{");
        Assert.Null(store.Get(first));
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
