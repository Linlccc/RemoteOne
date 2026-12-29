using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RemoteOne.Core;
using RemoteOne.Core.Rdp;

namespace RemoteOne.Tests;

/// <summary>假服务器只做到 TLS，用来验证凭据发送之前的证书检查；完整会话需要真实的 RDP 主机。</summary>
public sealed class RdpSessionTests : IDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;
    readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(20));
    readonly X509Certificate2 _certificate;

    public RdpSessionTests()
    {
        _listener.Start();
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=test-pc", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        _certificate = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    public void Dispose()
    {
        _listener.Stop();
        _certificate.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    CertificateTrustStore Store => new(Path.Combine(_directory, "certs.json"));
    string Endpoint => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    /// <summary>返回 TLS 建立后客户端发来的第一批数据的长度，0 表示客户端直接断开。</summary>
    async Task<int> ServeAsync()
    {
        using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
        var stream = client.GetStream();
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, _stop.Token);
        await stream.ReadExactlyAsync(new byte[(header[2] << 8 | header[3]) - 4], _stop.Token);
        // X.224 Connection Confirm，选择 CredSSP
        await stream.WriteAsync(new byte[] { 3, 0, 0, 19, 14, 0xD0, 0, 0, 0x12, 0x34, 0, 2, 0, 8, 0, 2, 0, 0, 0 }, _stop.Token);
        using var tls = new SslStream(stream);
        await tls.AuthenticateAsServerAsync(_certificate);
        try { return await tls.ReadAsync(new byte[4096], _stop.Token); }
        catch (IOException) { return 0; }
    }

    RdpSession Create(Func<CertificatePrompt, Task<bool>> confirm) =>
        new("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, new("user", "secret"), 1024, 768, Store, confirm, playAudio: true);

    [Fact]
    public async Task Rejected_certificate_stops_before_authentication()
    {
        CertificatePrompt? prompt = null;
        var server = ServeAsync();
        var session = Create(p => { prompt = p; return Task.FromResult(false); });
        var e = await Assert.ThrowsAsync<RemoteSessionException>(() => session.RunAsync(_stop.Token));
        Assert.Contains("证书", e.Message);
        Assert.Equal((Endpoint, "CN=test-pc", false), (prompt!.Endpoint, prompt.Subject, prompt.Changed));
        Assert.Equal(0, await server);
        Assert.Null(Store.Find(Endpoint));
    }

    [Fact]
    public async Task Trusted_certificate_is_remembered_and_authentication_starts()
    {
        for (int round = 0; round < 2; round++)
        {
            int prompts = 0;
            var server = ServeAsync();
            var session = Create(_ => { prompts++; return Task.FromResult(true); });
            await Assert.ThrowsAsync<RemoteSessionException>(() => session.RunAsync(_stop.Token));
            Assert.True(await server > 0);
            Assert.Equal(round == 0 ? 1 : 0, prompts);
        }
    }

    [Fact]
    public async Task Changed_certificate_is_flagged()
    {
        Store.Trust(Endpoint, "OLD");
        bool changed = false;
        var server = ServeAsync();
        await Assert.ThrowsAsync<RemoteSessionException>(() => Create(p => { changed = p.Changed; return Task.FromResult(false); }).RunAsync(_stop.Token));
        await server;
        Assert.True(changed);
    }
}
