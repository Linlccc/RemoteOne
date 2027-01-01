using Renci.SshNet;

namespace RemoteOne.Core.Ssh;

/// <summary>经一台 SSH 服务器去连另一台电脑：在本机开一个端口，连上它就等于由服务器去连目标。</summary>
internal sealed class SshTunnel : IDisposable
{
    readonly SshRoute _route;
    readonly SshClient _client;
    readonly ForwardedPortLocal _port;
    volatile Exception? _error;

    public int Port => (int)_port.BoundPort;

    SshTunnel(SshRoute route, SshClient client, string host, int port)
    {
        (_route, _client) = (route, client);
        client.KeepAliveInterval = SshSession.KeepAlive;
        _port = new("127.0.0.1", 0, host, (uint)port);
        _port.Exception += (_, e) => _error = e.Exception;
        client.AddForwardedPort(_port);
        _port.Start();
    }

    /// <param name="role">出错时怎么称呼 <paramref name="via"/>。</param>
    public static async Task<SshTunnel> OpenAsync(SshTarget via, string role, string host, int port, ServerIdentity identity, CancellationToken ct)
    {
        var route = new SshRoute(via, identity);
        SshClient? client = null;
        try
        {
            client = await route.ConnectAsync(info => new SshClient(info), null, ct);
            return new(route, client, host, port);
        }
        catch (Exception e)
        {
            if (client is not null) SshRoute.Disconnect(client);
            route.Dispose();
            if (ct.IsCancellationRequested || e is not (RemoteSessionException or IOException or System.Net.Sockets.SocketException or Renci.SshNet.Common.SshException)) throw;
            throw new RemoteSessionException($"{role} {via.Host}：{e.Message}", e) { IsNetworkFailure = e is not RemoteSessionException { IsNetworkFailure: false } };
        }
    }

    public void ForgetError() => _error = null;

    /// <summary>服务器连不上目标的原因。它从另一条路来，可能比连接断开晚一点；等一会儿还没有就返回 null。</summary>
    public async Task<string?> FindErrorAsync(CancellationToken ct)
    {
        for (int i = 0; i < 20 && _error is null; i++) await Task.Delay(50, ct);
        return _error?.Message;
    }

    /// <summary>先断开后来的，再断开前面的跳板机。</summary>
    public void Dispose()
    {
        SshRoute.Disconnect(_client);
        _route.Dispose();
    }
}
