using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteOne.Core.Ssh;

/// <param name="Jump">先登录这台，再由它去连目标；null 表示直接连。</param>
public sealed record SshTarget(string Host, int Port, Credentials Credentials, SshTarget? Jump = null);

/// <summary>
/// 到一台服务器的路：需要时先登录跳板机，再登录目标。同一条路上可以登录多次（命令行和文件传输各一次）。
/// </summary>
internal sealed class SshRoute(SshTarget target, ServerIdentity identity) : IDisposable
{
    readonly SemaphoreSlim _opening = new(1, 1);
    SshRoute? _jumpRoute;
    SshClient? _jump;
    ForwardedPortLocal? _tunnel;
    Exception? _tunnelError;

    /// <summary>先断开后来的，再断开跳板机。</summary>
    public void Dispose()
    {
        if (_jump is not null) Disconnect(_jump);
        _jumpRoute?.Dispose();
    }

    /// <summary>关闭时转发还有连接开着的话，SSH.NET 会一直等到超时。</summary>
    static readonly TimeSpan CloseTimeout = TimeSpan.FromMilliseconds(500);

    public static void Disconnect(BaseClient client)
    {
        client.ConnectionInfo.Timeout = CloseTimeout;
        client.Dispose();
    }

    /// <param name="banner">登录前服务器要显示的文字。</param>
    public async Task<T> ConnectAsync<T>(Func<ConnectionInfo, T> create, Action<string>? banner, CancellationToken ct) where T : BaseClient
    {
        using var key = OpenKey(target.Credentials);
        var (host, port) = await OpenJumpAsync(ct);
        // SSH.NET 等待指纹的回答有时限，而用户可能要去核对，所以没见过的指纹先断开，确认后再连一次；
        // 第二次给出的指纹仍要和确认过的一致
        while (true)
        {
            string? trusted = identity.FindHostKey(target.Host, target.Port);
            (string Type, string Fingerprint)? unknown = null;
            var client = create(new ConnectionInfo(host, port, target.Credentials.Username, Methods(key?.Source)) { Timeout = RemoteSession.ConnectTimeout });
            client.ConnectionInfo.AuthenticationBanner += (_, e) => banner?.Invoke(e.BannerMessage);
            client.HostKeyReceived += (_, e) =>
            {
                string fingerprint = "SHA256:" + e.FingerPrintSHA256;
                e.CanTrust = fingerprint == trusted;
                if (!e.CanTrust) unknown = (e.HostKeyName, fingerprint);
            };
            bool connected = false;
            try
            {
                await client.ConnectAsync(ct);
                SshSocket.DetectDeadPeer(client);
                client.ErrorOccurred += (_, _) => client.ConnectionInfo.Timeout = CloseTimeout;
                connected = true;
                return client;
            }
            catch (Exception) when (ct.IsCancellationRequested || unknown is not null) { ct.ThrowIfCancellationRequested(); }
            catch (SshAuthenticationException e) { throw new RemoteSessionException(Explain(e), e); }
            catch (Exception e) when (_tunnel is not null && e is SshConnectionException or SocketException)
            {
                for (int i = 0; i < 20 && _tunnelError is null; i++) await Task.Delay(50, ct); // 原因从跳板机那边来，可能晚一点
                throw new RemoteSessionException($"跳板机连不上 {target.Host}:{target.Port}" + (_tunnelError is { } reason ? "：" + reason.Message : ""), e) { IsNetworkFailure = true };
            }
            catch (SshOperationTimeoutException e) { throw new RemoteSessionException($"连接 {target.Host}:{target.Port} 超时", e) { IsNetworkFailure = true }; }
            catch (SshConnectionException e) { throw new RemoteSessionException("连接失败：" + e.Message, e) { IsNetworkFailure = true }; }
            catch (SshException e) { throw new RemoteSessionException("连接失败：" + e.Message, e); }
            finally { if (!connected) client.Dispose(); }
            await identity.ConfirmHostKeyAsync(target.Host, target.Port, unknown!.Value.Type, unknown.Value.Fingerprint);
        }
    }

    /// <summary>实际要连的地址：直接连时是目标，有跳板机时是通往目标的本机端口。</summary>
    async Task<(string Host, int Port)> OpenJumpAsync(CancellationToken ct)
    {
        if (target.Jump is not { } jump) return (target.Host, target.Port);
        await _opening.WaitAsync(ct);
        try
        {
            if (_tunnel is null)
            {
                _jumpRoute = new SshRoute(jump, identity);
                try { _jump = await _jumpRoute.ConnectAsync(info => new SshClient(info), null, ct); }
                catch (Exception e) when (e is RemoteSessionException or IOException or SocketException)
                {
                    throw new RemoteSessionException($"跳板机 {jump.Host}：{e.Message}", e) { IsNetworkFailure = e is not RemoteSessionException { IsNetworkFailure: false } };
                }
                _jump.KeepAliveInterval = SshSession.KeepAlive;
                var tunnel = new ForwardedPortLocal("127.0.0.1", 0, target.Host, (uint)target.Port);
                tunnel.Exception += (_, e) => _tunnelError = e.Exception;
                _jump.AddForwardedPort(tunnel);
                tunnel.Start();
                _tunnel = tunnel;
            }
            _tunnelError = null;
            return ("127.0.0.1", (int)_tunnel.BoundPort);
        }
        finally { _opening.Release(); }
    }

    sealed record LoginKey(IPrivateKeySource Source) : IDisposable
    {
        public void Dispose() => (Source as IDisposable)?.Dispose();
    }

    static LoginKey? OpenKey(Credentials credentials) =>
        credentials.KeyFile.Length == 0 ? null
        : SshAgent.IsAgent(credentials.KeyFile) ? new(SshAgent.Open(credentials.KeyFile))
        : new(SshKeyFile.Open(credentials.KeyFile, credentials.Password) ?? throw new RemoteSessionException("这个密钥需要口令"));

    AuthenticationMethod[] Methods(IPrivateKeySource? key)
    {
        var credentials = target.Credentials;
        if (key is not null) return [new PrivateKeyAuthenticationMethod(credentials.Username, key)];
        // 不少服务器关掉了“password”，改用逐项提问的方式要密码。只回答第一个不回显的问题：
        // 之后的多半是验证码，把密码填进去没有用
        var interactive = new KeyboardInteractiveAuthenticationMethod(credentials.Username);
        bool answered = false;
        interactive.AuthenticationPrompt += (_, e) =>
        {
            foreach (var prompt in e.Prompts)
            {
                prompt.Response = "";
                if (prompt.IsEchoed || answered) continue;
                prompt.Response = credentials.Password;
                answered = true;
            }
        };
        return [new PasswordAuthenticationMethod(credentials.Username, credentials.Password), interactive];
    }

    string Explain(SshAuthenticationException e)
    {
        bool withKey = target.Credentials.KeyFile.Length > 0;
        // 服务器列出的登录方式里没有我们用的那种
        if (e.Message.StartsWith("No suitable", StringComparison.Ordinal))
            return withKey ? "登录失败：服务器不接受密钥登录" : "登录失败：服务器不接受密码登录，请改用密钥";
        return !withKey ? "登录失败：用户名或密码不对"
            : SshAgent.IsAgent(target.Credentials.KeyFile) ? "登录失败：用户名不对，或服务器上没有登记 ssh-agent 里的密钥"
            : "登录失败：用户名不对，或服务器上没有登记这个密钥";
    }
}
