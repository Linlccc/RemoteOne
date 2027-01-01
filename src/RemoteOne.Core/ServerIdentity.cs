using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RemoteOne.Core;

/// <summary>核对 TLS 服务器的身份：系统信任的直接通过，其余由用户确认指纹并记住。</summary>
/// <param name="via">经哪台 SSH 服务器去连，如“nas:22”；直接连时为空。内网地址在每个网络里指的电脑不同，所以分开记。</param>
public sealed class ServerIdentity(CertificateTrustStore trustStore, Func<CertificatePrompt, Task<bool>> confirm, string via = "")
{
    /// <summary>登录时服务器另外提的问题（例如验证码）由它去问用户，返回每个问题的回答，用户取消时返回 null；没有设置时不回答。</summary>
    public Func<LoginQuestions, Task<string[]?>>? Ask { get; init; }

    string Endpoint(string host, int port) => CertificateTrustStore.Endpoint(host, port, via);

    /// <summary>显示给用户看的地址。</summary>
    string Shown(string host, int port) => CertificateTrustStore.Endpoint(host, port) + (via.Length > 0 ? $"（经 {via}）" : "");

    string MacEndpoint(string host, int port) => CertificateTrustStore.MacEndpoint(host, port, via);

    /// <summary>握手并核对证书。返回前不会发送任何凭据；不受信任时抛 <see cref="RemoteSessionException"/>。</summary>
    internal async Task<(SslStream Tls, byte[] PublicKey)> AuthenticateAsync(
        Stream transport, string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        var errors = SslPolicyErrors.None;
        // 回调只记录结果，真正的信任判断在下面
        var tls = new SslStream(transport, false, (_, _, _, e) => { errors = e; return true; });
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(timeout);
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host, AllowTlsResume = false }, limit.Token);
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new RemoteSessionException("TLS 握手超时", e) { IsNetworkFailure = true };
            }
            catch (System.Security.Authentication.AuthenticationException e)
            {
                throw new RemoteSessionException("TLS 握手失败：" + e.Message, e);
            }
        }

        using var certificate = new X509Certificate2(tls.RemoteCertificate ?? throw new RemoteSessionException("服务器没有提供证书"));
        if (errors != SslPolicyErrors.None)
        {
            string endpoint = Endpoint(host, port);
            string fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
            string? known = trustStore.Find(endpoint);
            if (known != fingerprint)
            {
                if (!await confirm(new(Shown(host, port), certificate.Subject, fingerprint, Changed: known is not null)))
                    throw new RemoteSessionException("未信任服务器证书，已取消连接");
                trustStore.Trust(endpoint, fingerprint);
            }
        }
        return (tls, certificate.GetPublicKey());
    }

    /// <summary>信任过的 SSH 服务器指纹，没有连过时为 null。</summary>
    internal string? FindHostKey(string host, int port) => trustStore.Find(CertificateTrustStore.SshEndpoint(host, port));

    /// <summary>由用户确认 SSH 服务器的密钥并记住；用户拒绝时抛 <see cref="RemoteSessionException"/>。</summary>
    internal async Task ConfirmHostKeyAsync(string host, int port, string keyType, string fingerprint)
    {
        bool changed = FindHostKey(host, port) is not null;
        if (!await confirm(new(CertificateTrustStore.Endpoint(host, port), keyType, fingerprint, changed, IdentityKind.SshKey)))
            throw new RemoteSessionException("未信任服务器的指纹，已取消连接");
        trustStore.Trust(CertificateTrustStore.SshEndpoint(host, port), fingerprint);
    }

    /// <summary>核对 Mac“屏幕共享”的公钥，没见过或变了就由用户确认并记住；用户拒绝时抛 <see cref="RemoteSessionException"/>。</summary>
    internal async Task VerifyMacKeyAsync(string host, int port, byte[] publicKey)
    {
        string endpoint = MacEndpoint(host, port), fingerprint = Convert.ToHexString(SHA256.HashData(publicKey));
        string? known = trustStore.Find(endpoint);
        if (known == fingerprint) return;
        if (!await confirm(new(Shown(host, port), "Mac 屏幕共享", fingerprint, Changed: known is not null, IdentityKind.MacKey)))
            throw new RemoteSessionException("未信任这台 Mac 的指纹，已取消连接");
        trustStore.Trust(endpoint, fingerprint);
    }

    /// <summary>这里以前是一台会加密的 Mac。</summary>
    internal bool KnowsMac(string host, int port) => trustStore.Find(MacEndpoint(host, port)) is not null;

    /// <summary>以前会加密的 Mac 这次不加密：由用户决定是否继续，同意后不再当它是那台 Mac。</summary>
    internal async Task ConfirmWithoutEncryptionAsync(string host, int port)
    {
        if (!await confirm(new(Shown(host, port), "没有加密", "", Changed: true, IdentityKind.MacWithoutEncryption)))
            throw new RemoteSessionException("对方这次没有提供加密，已取消连接");
        trustStore.Remove(MacEndpoint(host, port));
    }
}
