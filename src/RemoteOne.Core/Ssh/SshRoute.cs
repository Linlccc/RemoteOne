using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteOne.Core.Ssh;

/// <param name="Jump">先登录这台，再由它去连目标；null 表示直接连。</param>
public sealed record SshTarget(string Host, int Port, Credentials Credentials, SshTarget? Jump = null)
{
    public bool Compress { get; init; }

    /// <summary>隔多久发一次保活。</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>经代理服务器连接；有跳板机时用跳板机自己的。</summary>
    public SshProxy? Proxy { get; init; }
}

public sealed record SshProxy(ProxyKind Kind, string Host, int Port);

/// <summary>
/// 到一台服务器的路：需要时先登录跳板机，再登录目标。同一条路上可以登录多次（命令行和文件传输各一次）。
/// </summary>
internal sealed class SshRoute(SshTarget target, ServerIdentity identity) : IDisposable
{
    readonly SemaphoreSlim _opening = new(1, 1);
    SshTunnel? _tunnel;

    public void Dispose() => _tunnel?.Dispose();

    /// <summary>关闭时转发还有连接开着的话，SSH.NET 会一直等到超时。</summary>
    static readonly TimeSpan CloseTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>等用户回答验证码的时限，和多数服务器留给登录的时间一样。</summary>
    static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(2), LoginTimeout = TimeSpan.FromSeconds(30);

    public TimeSpan KeepAlive => target.KeepAlive;

    public static void Disconnect(BaseClient client)
    {
        client.ConnectionInfo.Timeout = CloseTimeout;
        client.Dispose();
    }

    /// <param name="banner">登录前服务器要显示的文字。</param>
    public async Task<T> ConnectAsync<T>(Func<ConnectionInfo, T> create, Action<string>? banner, CancellationToken ct) where T : BaseClient
    {
        SshAgentForwarding.Prepare();
        using var key = OpenKey(target.Credentials);
        var (host, port) = await OpenJumpAsync(ct);
        // SSH.NET 等待指纹的回答有时限，而用户可能要去核对，所以没见过的指纹先断开，确认后再连一次；
        // 第二次给出的指纹仍要和确认过的一致
        while (true)
        {
            string? trusted = identity.FindHostKey(target.Host, target.Port);
            (string Type, string Fingerprint)? unknown = null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var questions = new Questions(target, identity, limit);
            var client = create(Describe(host, port, Methods(key?.Source, questions)));
            client.ConnectionInfo.AuthenticationBanner += (_, e) => banner?.Invoke(e.BannerMessage);
            client.HostKeyReceived += (_, e) =>
            {
                string fingerprint = "SHA256:" + e.FingerPrintSHA256;
                e.CanTrust = fingerprint == trusted;
                if (!e.CanTrust) unknown = (e.HostKeyName, fingerprint);
                // SSH.NET 等登录结果也用这个时限，而用户可能要去找验证码，所以放长，另外自己计时
                client.ConnectionInfo.Timeout = AnswerTimeout + LoginTimeout;
                limit.CancelAfter(LoginTimeout);
            };
            bool connected = false;
            Task connecting = Task.CompletedTask;
            try
            {
                connecting = client.ConnectAsync(ct);
                await connecting.WaitAsync(limit.Token);
                client.ConnectionInfo.Timeout = RemoteSession.ConnectTimeout;
                SshSocket.DetectDeadPeer(client);
                client.ErrorOccurred += (_, _) => client.ConnectionInfo.Timeout = CloseTimeout;
                connected = true;
                return client;
            }
            catch (Exception) when (ct.IsCancellationRequested || unknown is not null) { ct.ThrowIfCancellationRequested(); }
            catch (OperationCanceledException e) { throw new RemoteSessionException($"登录 {target.Host}:{target.Port} 超时", e) { IsNetworkFailure = !questions.Asked }; }
            catch (Exception e) when (questions.Canceled) { throw new RemoteSessionException("已取消登录", e); }
            catch (SshAuthenticationException e) when (questions.Asked) { throw new RemoteSessionException("登录失败：服务器没有接受填写的内容", e) { RejectedBy = target.Host }; }
            catch (SshAuthenticationException e) { throw new RemoteSessionException(Explain(e), e) { RejectedBy = target.Host }; }
            catch (Exception e) when (_tunnel is not null && e is SshConnectionException or SocketException)
            {
                string? reason = await _tunnel.FindErrorAsync(ct);
                throw new RemoteSessionException($"跳板机连不上 {target.Host}:{target.Port}" + (reason is null ? "" : "：" + reason), e) { IsNetworkFailure = true };
            }
            catch (SshOperationTimeoutException e) { throw new RemoteSessionException($"连接 {target.Host}:{target.Port} 超时", e) { IsNetworkFailure = true }; }
            catch (SshConnectionException e) { throw new RemoteSessionException("连接失败：" + e.Message, e) { IsNetworkFailure = true }; }
            catch (SshException e) { throw new RemoteSessionException("连接失败：" + e.Message, e); }
            finally
            {
                // 登录到一半时取消不了，等它自己结束再关闭
                if (!connected) _ = connecting.ContinueWith(_ => client.Dispose(), TaskScheduler.Default);
            }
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
            _tunnel ??= await SshTunnel.OpenAsync(jump, "跳板机", target.Host, target.Port, identity, ct);
            _tunnel.ForgetError();
            return ("127.0.0.1", _tunnel.Port);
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

    ConnectionInfo Describe(string host, int port, AuthenticationMethod[] methods)
    {
        string user = target.Credentials.Username;
        var info = target is { Jump: null, Proxy: { } proxy }
            ? new ConnectionInfo(host, port, user, proxy.Kind == ProxyKind.Http ? ProxyTypes.Http : ProxyTypes.Socks5, proxy.Host, proxy.Port, "", "", methods)
            : new ConnectionInfo(host, port, user, methods);
        info.Timeout = RemoteSession.ConnectTimeout;
        // 双方都支持的方式里，用我们排在最前面的
        if (target.Compress && info.CompressionAlgorithms.Remove("none", out var none)) info.CompressionAlgorithms.Add("none", none);
        return info;
    }

    static AuthenticationMethod[] Methods(IPrivateKeySource? key, Questions questions)
    {
        var credentials = questions.Credentials;
        // 不少服务器关掉了“password”，改用逐项提问的方式要密码；两步验证也用它，有的在密钥通过之后再问
        var interactive = new KeyboardInteractiveAuthenticationMethod(credentials.Username);
        interactive.AuthenticationPrompt += (_, e) => questions.Answer(e, credentials.KeyFile.Length == 0 ? credentials.Password : null);
        if (key is null) return [new PasswordAuthenticationMethod(credentials.Username, credentials.Password), interactive];
        var withKey = new PrivateKeyAuthenticationMethod(credentials.Username, key);
        return questions.CanAsk ? [withKey, interactive] : [withKey];
    }

    /// <summary>回答服务器在登录时提的问题：密码自动填，其余的去问用户。</summary>
    sealed class Questions(SshTarget target, ServerIdentity identity, CancellationTokenSource limit)
    {
        bool _usedPassword;

        public Credentials Credentials => target.Credentials;
        public bool CanAsk => identity.Ask is not null;
        public bool Asked { get; private set; }
        public bool Canceled { get; private set; }

        /// <summary>在 SSH.NET 自己的线程上调用，返回时就会把回答发出去。</summary>
        public void Answer(AuthenticationPromptEventArgs e, string? password)
        {
            List<AuthenticationPrompt> unknown = [];
            foreach (var prompt in e.Prompts)
            {
                prompt.Response = "";
                // 认不出是不是密码、又没人可问时，第一个不回显的问题多半就是
                bool isPassword = !prompt.IsEchoed && (!CanAsk || AsksPassword(prompt.Request));
                if (!isPassword) unknown.Add(prompt);
                else if (password is null && CanAsk) unknown.Add(prompt);
                else if (!_usedPassword) (prompt.Response, _usedPassword) = (password ?? "", true); // 再问一次说明密码不对，不重复发
            }
            if (unknown.Count == 0 || identity.Ask is null || Canceled) return;

            Asked = true;
            limit.CancelAfter(AnswerTimeout);
            string[]? answers = null;
            try
            {
                answers = identity.Ask(new($"{target.Credentials.Username}@{target.Host}", e.Instruction ?? "", [.. unknown.Select(p => new LoginQuestion(p.Request.Trim(), p.IsEchoed))]))
                    .WaitAsync(limit.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { return; }
            if (answers is null)
            {
                Canceled = true;
                return;
            }
            limit.CancelAfter(LoginTimeout);
            for (int i = 0; i < unknown.Count && i < answers.Length; i++) unknown[i].Response = answers[i];
        }

        static bool AsksPassword(string text) =>
            text.Contains("password", StringComparison.OrdinalIgnoreCase) && !text.Contains("one-time", StringComparison.OrdinalIgnoreCase)
            || text.Contains("密码", StringComparison.Ordinal) && !text.Contains("动态", StringComparison.Ordinal);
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
