using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RemoteOne.Core;

/// <summary>核对 TLS 服务器的身份：系统信任的直接通过，其余由用户确认指纹并记住。</summary>
public sealed class ServerIdentity(CertificateTrustStore trustStore, Func<CertificatePrompt, Task<bool>> confirm)
{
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
            string endpoint = CertificateTrustStore.Endpoint(host, port);
            string fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
            string? known = trustStore.Find(endpoint);
            if (known != fingerprint)
            {
                if (!await confirm(new(endpoint, certificate.Subject, fingerprint, Changed: known is not null)))
                    throw new RemoteSessionException("未信任服务器证书，已取消连接");
                trustStore.Trust(endpoint, fingerprint);
            }
        }
        return (tls, certificate.GetPublicKey());
    }
}
