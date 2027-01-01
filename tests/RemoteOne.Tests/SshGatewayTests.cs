using System.Net;
using System.Net.Sockets;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;
using RemoteOne.Core.Vnc;

namespace RemoteOne.Tests;

/// <summary>先登录 SSH 服务器，再由它去连 VNC。RDP 走的是同一段代码。</summary>
public sealed class SshGatewayTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;
    readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    readonly List<CertificatePrompt> _prompts = [];

    public void Dispose()
    {
        _stop.Cancel();
        Directory.Delete(_directory, recursive: true);
    }

    CertificateTrustStore Trust => new(Path.Combine(_directory, "trust.json"));

    VncSession Session(LocalSshd ssh, int port, string key = "ed25519", string user = "", string password = "")
    {
        var identity = new ServerIdentity(Trust, p => { _prompts.Add(p); return Task.FromResult(true); }, $"127.0.0.1:{ssh.Port}");
        return new("127.0.0.1", port, new(user, password), identity: identity)
        {
            Gateway = new(new("127.0.0.1", ssh.Port, new(Environment.UserName, "", KeyFile: ssh.PathOf(key))), identity),
        };
    }

    [SshdFact]
    public async Task Vnc_goes_through_ssh_and_notices_when_it_drops()
    {
        using var ssh = new LocalSshd();
        using var vnc = new FakeVncServer { VeNCrypt = [262], Username = "lin", Password = "password" };
        var run = Session(ssh, vnc.Port, user: "lin", password: "password").RunAsync(_stop.Token);
        await vnc.SendUpdateAsync(FakeVncServer.Raw(0, 0, 100, 80, (_, _) => 0x123456));
        vnc.UpdateRequests.Take(_stop.Token);

        Assert.Equal([IdentityKind.SshKey, IdentityKind.Certificate], _prompts.Select(p => p.Kind));
        Assert.Equal($"127.0.0.1:{vnc.Port}（经 127.0.0.1:{ssh.Port}）", _prompts[1].Endpoint);
        // 经不同的服务器去连同一个地址，是不同的电脑
        Assert.NotNull(Trust.Find($"127.0.0.1:{vnc.Port} via 127.0.0.1:{ssh.Port}"));
        Assert.Null(Trust.Find($"127.0.0.1:{vnc.Port}"));

        ssh.DropConnections();
        Assert.True((await Assert.ThrowsAsync<RemoteSessionException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)))).IsNetworkFailure);
    }

    [SshdFact]
    public async Task Closing_the_session_closes_the_tunnel()
    {
        using var ssh = new LocalSshd();
        using var vnc = new FakeVncServer();
        using var stop = new CancellationTokenSource();
        var run = Session(ssh, vnc.Port).RunAsync(stop.Token);
        vnc.UpdateRequests.Take(_stop.Token);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 100 && ssh.ConnectionCount > 0; i++) await Task.Delay(50);
        Assert.Equal(0, ssh.ConnectionCount);
    }

    [SshdFact]
    public async Task A_silent_target_is_explained()
    {
        using var ssh = new LocalSshd();
        using var silent = new TcpListener(IPAddress.Loopback, 0); // 接受连接但什么都不说
        silent.Start();
        var error = await Assert.ThrowsAsync<RemoteSessionException>(() => Session(ssh, ((IPEndPoint)silent.LocalEndpoint).Port).RunAsync(_stop.Token));
        Assert.Contains("目标一直没有回应", error.Message);
    }

    [SshdFact]
    public async Task Says_which_side_failed()
    {
        using var ssh = new LocalSshd();
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int closed = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var unreachable = await Assert.ThrowsAsync<RemoteSessionException>(() => Session(ssh, closed).RunAsync(_stop.Token));
        Assert.StartsWith("SSH 服务器 127.0.0.1 连不上目标：", unreachable.Message);
        Assert.True(unreachable.IsNetworkFailure);

        var refused = await Assert.ThrowsAsync<RemoteSessionException>(() => Session(ssh, closed, key: "stranger").RunAsync(_stop.Token));
        Assert.StartsWith("SSH 服务器 127.0.0.1：登录失败", refused.Message);
        Assert.False(refused.IsNetworkFailure); // 不会一直自动重连
    }
}
