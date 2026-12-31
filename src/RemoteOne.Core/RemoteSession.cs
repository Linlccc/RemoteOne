using System.Net.Sockets;

namespace RemoteOne.Core;

public sealed class RemoteSessionException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>网络原因造成，稍后重试可能成功；登录失败、证书不受信任等不算。</summary>
    public bool IsNetworkFailure { get; init; }
}

/// <param name="KeyFile">SSH 私钥文件；填写时 <paramref name="Password"/> 是它的口令。</param>
public sealed record Credentials(string Username, string Password, string Domain = "", string KeyFile = "");

public enum IdentityKind
{
    /// <summary>TLS 证书。</summary>
    Certificate,
    /// <summary>SSH 服务器的密钥。</summary>
    SshKey,
    /// <summary>Mac“屏幕共享”的密钥。</summary>
    MacKey,
    /// <summary>以前信任过的 Mac 这次不提供加密，没有指纹。</summary>
    MacWithoutEncryption,
}

/// <param name="Changed">和上次信任的不同。</param>
public sealed record CertificatePrompt(string Endpoint, string Subject, string Fingerprint, bool Changed, IdentityKind Kind = IdentityKind.Certificate);

/// <summary>远端光标：预乘 Alpha 的 BGRA 像素。尺寸为 0 表示隐藏。</summary>
public sealed record CursorImage(int Width, int Height, int HotspotX, int HotspotY, byte[] Pixels);

public sealed record SessionConnected(string DesktopName);
public sealed record FrameUpdated;
/// <summary><paramref name="Image"/> 为 null 表示用本地默认光标。</summary>
public sealed record CursorChanged(CursorImage? Image);
public sealed record ClipboardReceived(string Text);

/// <summary>会话事件，在网络线程上触发。</summary>
public union SessionEvent(SessionConnected, FrameUpdated, CursorChanged, ClipboardReceived);

[Flags]
public enum RemoteButtons { None = 0, Left = 1, Right = 2, Middle = 4, X1 = 8, X2 = 16 }

/// <param name="Code">物理键，W3C <c>KeyboardEvent.code</c> 拼写（如 <c>KeyA</c>）。</param>
/// <param name="Key">逻辑键，W3C <c>KeyboardEvent.key</c> 拼写（如 <c>a</c>、<c>Enter</c>）。</param>
public readonly record struct KeyInput(string Code, string Key, bool Down);

/// <summary>一次远程会话。画面类的协议见 <see cref="DesktopSession"/>，命令行见 <see cref="TerminalSession"/>。</summary>
public abstract class RemoteSession
{
    protected internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    public event Action<SessionEvent>? EventRaised;

    protected virtual void Raise(SessionEvent e) => EventRaised?.Invoke(e);

    /// <summary>连接并一直运行到会话结束。正常断开时返回，失败时抛 <see cref="RemoteSessionException"/>。</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            // 协议解码是 CPU 活，不能留在调用方的界面线程上
            await Task.Run(() => RunCoreAsync(cancellationToken), cancellationToken);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { }
        catch (EndOfStreamException e) { throw new RemoteSessionException("远端关闭了连接", e) { IsNetworkFailure = true }; }
        catch (Exception e) when (e is IOException or SocketException)
        {
            throw new RemoteSessionException("网络错误：" + e.Message, e) { IsNetworkFailure = true };
        }
    }

    protected abstract Task RunCoreAsync(CancellationToken cancellationToken);

    protected static async Task<TcpClient> ConnectTcpAsync(string host, int port, CancellationToken cancellationToken)
    {
        var client = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await client.ConnectAsync(host, port, timeout.Token);
            // 拔网线或电脑休眠后对方不会发来任何消息，靠保活约半分钟内发现
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            return client;
        }
        catch (Exception e)
        {
            client.Dispose();
            if (e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new RemoteSessionException($"连接 {host}:{port} 超时", e) { IsNetworkFailure = true };
            throw;
        }
    }
}
