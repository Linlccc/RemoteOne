using System.Security.Cryptography;
using RemoteOne.Core;
using RemoteOne.Core.Vnc;

namespace RemoteOne.Tests;

/// <summary>连接 Mac 时的指纹确认和整个连接的加密。</summary>
public sealed class MacEncryptionTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;
    readonly RSA _key = RSA.Create(2048);
    readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    readonly List<CertificatePrompt> _prompts = [];
    bool _accept = true;

    CertificateTrustStore Trust => new(Path.Combine(_directory, "trust.json"));

    public void Dispose()
    {
        _stop.Dispose();
        _key.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    FakeVncServer Mac(bool answers = true, int clients = 1) => new()
    {
        MacKey = _key, Security = 30, Username = "lin", Password = "password", AnswersEncryption = answers, MaxClients = clients,
    };

    VncSession Session(FakeVncServer server, string user = "lin", string password = "password", bool required = false) => new(
        "127.0.0.1", server.Port, new(user, password), requireEncryption: required,
        identity: new(Trust, prompt => { _prompts.Add(prompt); return Task.FromResult(_accept); }));

    async Task<string> ErrorOf(VncSession session) =>
        (await Assert.ThrowsAsync<RemoteSessionException>(() => session.RunAsync(_stop.Token))).Message;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Everything_after_login_is_encrypted(bool required)
    {
        using var server = Mac(clients: 2);
        for (int round = 0; round < 2; round++)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var session = Session(server, required: required);
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.EventRaised += e => { if (e is SessionConnected) connected.TrySetResult(); };
            var run = session.RunAsync(stop.Token);
            session.SendKey(new("KeyA", "a", true)); // 还没加密，不能发出去
            await connected.Task.WaitAsync(stop.Token);
            session.SendKey(new("KeyB", "b", true));
            Assert.False(server.UpdateRequests.Take(stop.Token));
            Assert.Equal((0x62u, true), server.Keys.Take(stop.Token));
            Assert.Empty(server.PlainMessages);

            if (round == 0)
            {
                await server.SendUpdateAsync(FakeVncServer.Raw(0, 0, 100, 80, (x, y) => (uint)(y * 256 + x))); // 比一个包大得多的画面由服务器分包
                await server.SendRawAsync([2]);
                var time = System.Diagnostics.Stopwatch.StartNew();
                while (session.Framebuffer.Pixels[^3] != 79 && time.Elapsed.TotalSeconds < 10) await Task.Delay(10, stop.Token);
                Assert.Equal(new byte[] { 99, 79 }, session.Framebuffer.Pixels[^4..^2]);
            }
            await stop.CancelAsync();
            await run;
        }
        var prompt = Assert.Single(_prompts); // 第二次已经认识
        Assert.Equal((IdentityKind.MacKey, false, Convert.ToHexString(SHA256.HashData(_key.ExportSubjectPublicKeyInfo()))), (prompt.Kind, prompt.Changed, prompt.Fingerprint));
    }

    [Fact]
    public async Task Rejected_or_changed_fingerprint_gets_no_password()
    {
        _accept = false;
        using var server = Mac(clients: 2);
        Assert.Contains("指纹", await ErrorOf(Session(server)));
        Trust.Trust(CertificateTrustStore.MacEndpoint("127.0.0.1", server.Port), "other");
        Assert.Contains("指纹", await ErrorOf(Session(server)));
        Assert.Equal([false, true], _prompts.Select(p => p.Changed));
        Assert.False(server.ReceivedCredentials);
        Assert.Equal("other", Trust.Find(CertificateTrustStore.MacEndpoint("127.0.0.1", server.Port)));
    }

    [Fact]
    public async Task Wrong_password_is_reported()
    {
        using var server = Mac();
        Assert.Contains("检查用户名和密码", await ErrorOf(Session(server, password: "wrong")));
    }

    [Fact]
    public async Task Never_continues_in_the_clear_when_the_mac_ignores_encryption()
    {
        using var server = Mac(answers: false);
        Assert.Contains("没有启用加密", await ErrorOf(Session(server)));
        Assert.Empty(server.PlainMessages);
    }

    [Fact]
    public async Task Encryption_needs_an_account()
    {
        using var server = Mac();
        Assert.Contains("用户名和密码", await ErrorOf(Session(server, user: "", required: true)));
        Assert.Empty(_prompts);
    }

    [Fact]
    public async Task Asks_before_a_known_mac_goes_without_encryption()
    {
        using var server = new FakeVncServer { Security = 30, Username = "lin", Password = "password", MaxClients = 2 };
        string endpoint = CertificateTrustStore.MacEndpoint("127.0.0.1", server.Port);
        Trust.Trust(endpoint, "known");
        _accept = false;
        Assert.Contains("加密", await ErrorOf(Session(server)));
        Assert.NotNull(Trust.Find(endpoint));
        _accept = true;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var run = Session(server).RunAsync(stop.Token);
        Assert.False(server.UpdateRequests.Take(stop.Token));
        Assert.All(_prompts, p => Assert.Equal(IdentityKind.MacWithoutEncryption, p.Kind));
        Assert.Equal(2, _prompts.Count);
        Assert.Null(Trust.Find(endpoint));
        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Packets_keep_the_wire_format()
    {
        // 密文用独立的实现逐字节核对，不只是自己加密自己解
        byte[] key = [.. Enumerable.Range(1, 16).Select(i => (byte)i)], iv = new byte[16];
        var wire = new MemoryStream();
        var writer = new AppleSecureStream(Stream.Null, wire, key, iv);
        await writer.WriteAsync("hello"u8.ToArray());
        byte[] sent = wire.ToArray();
        Assert.Equal((0, 32, 34), (sent[0], sent[1], sent.Length));
        using var aes = Aes.Create();
        aes.Key = key;
        byte[] plain = aes.DecryptCbc(sent.AsSpan(2), iv, PaddingMode.None);
        Assert.Equal((byte[])[0, 5, .. "hello"u8, 0, 0, 0, 0, 0], plain[..12]);
        Assert.Equal(SHA1.HashData((byte[])[0, 0, 0, 0, .. plain[..12]]), plain[12..]);
    }

    [Fact]
    public async Task Changed_replayed_or_reordered_packets_are_refused()
    {
        byte[] key = RandomNumberGenerator.GetBytes(16), iv = RandomNumberGenerator.GetBytes(16), data = RandomNumberGenerator.GetBytes(200_000);
        var wire = new MemoryStream();
        var writer = new AppleSecureStream(Stream.Null, wire, key, iv);
        await writer.WriteAsync(data); // 超过一个包，自动分开
        byte[] good = wire.ToArray();
        var read = new byte[data.Length];
        await new AppleSecureStream(new MemoryStream(good), Stream.Null, key, iv).ReadExactlyAsync(read);
        Assert.Equal(data, read);

        int first = 2 + good[0] * 256 + good[1];
        byte[] changed = [.. good], header = [.. good];
        changed[first - 40] ^= 1;
        header[1] ^= 1;
        byte[] replayed = [.. good[..first], .. good[..first]], dropped = good[first..];
        foreach (byte[] bad in new[] { changed, header, replayed, dropped })
            await Assert.ThrowsAsync<RemoteSessionException>(async () => await new AppleSecureStream(new MemoryStream(bad), Stream.Null, key, iv).ReadExactlyAsync(read));
    }
}
