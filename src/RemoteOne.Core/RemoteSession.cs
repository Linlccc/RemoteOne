using System.Net.Sockets;
using RemoteOne.Core.Ssh;

namespace RemoteOne.Core;

public sealed class RemoteSessionException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>网络原因造成，稍后重试可能成功；登录失败、证书不受信任等不算。</summary>
    public bool IsNetworkFailure { get; init; }

    /// <summary>哪台服务器没有接受用户名或密码；不是登录失败时为 null。</summary>
    public string? RejectedBy { get; init; }

    /// <summary>画面编码不支持，换一种传画面的方式重新连接就行。</summary>
    internal bool IsUnsupportedGraphics { get; init; }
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

/// <param name="Text">服务器给的文字，例如“Verification code:”。</param>
/// <param name="IsEchoed">输入时可以显示出来；否则像密码一样遮住。</param>
public sealed record LoginQuestion(string Text, bool IsEchoed);

/// <param name="Instruction">服务器对这一组问题的说明，可能为空。</param>
public sealed record LoginQuestions(string Endpoint, string Instruction, IReadOnlyList<LoginQuestion> Questions);

/// <summary>远端光标：预乘 Alpha 的 BGRA 像素。尺寸为 0 表示隐藏。</summary>
public sealed record CursorImage(int Width, int Height, int HotspotX, int HotspotY, byte[] Pixels);

/// <param name="IsSilent">用户还没答复系统的声音权限，这次连接没有声音。</param>
public sealed record SessionConnected(string DesktopName, bool IsSilent = false);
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

/// <param name="Identity">用来核对这台 SSH 服务器的指纹。</param>
public sealed record SshGateway(SshTarget Target, ServerIdentity Identity);

/// <summary>一次远程会话。画面类的协议见 <see cref="DesktopSession"/>，命令行见 <see cref="TerminalSession"/>。</summary>
public abstract class RemoteSession
{
    protected internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    public event Action<SessionEvent>? EventRaised;

    /// <summary>先登录这台 SSH 服务器，再由它去连目标；null 表示直接连。用于画面会话，命令行有自己的跳板机。</summary>
    public SshGateway? Gateway { get; init; }

    SshTunnel? _tunnel;
    volatile bool _wasConnected;

    protected virtual void Raise(SessionEvent e)
    {
        if (e is SessionConnected) _wasConnected = true;
        EventRaised?.Invoke(e);
    }

    /// <summary>连接并一直运行到会话结束。正常断开时返回，失败时抛 <see cref="RemoteSessionException"/>。</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            // 协议解码是 CPU 活，不能留在调用方的界面线程上
            await Task.Run(() => RunCoreAsync(cancellationToken), cancellationToken);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { }
        // SSH 服务器连不上目标时，这边只看到连接一打开就断了
        catch (Exception e) when (_tunnel is not null && !_wasConnected && e is IOException or SocketException or RemoteSessionException { IsNetworkFailure: true, InnerException: not OperationCanceledException })
        {
            string? reason = null;
            try { reason = await _tunnel!.FindErrorAsync(cancellationToken); }
            catch (OperationCanceledException) { return; }
            if (reason is null && e is RemoteSessionException) throw;
            throw new RemoteSessionException($"SSH 服务器 {Gateway!.Target.Host} 连不上目标：" + (reason ?? e.Message), e) { IsNetworkFailure = true };
        }
        // 目标没有开机时，SSH 服务器那边要等很久才有结果，这边先到了时限
        catch (RemoteSessionException e) when (_tunnel is not null && !_wasConnected && e.InnerException is OperationCanceledException)
        {
            throw new RemoteSessionException($"经 SSH 服务器 {Gateway!.Target.Host} 连接时，目标一直没有回应。它可能没有开机，或地址和端口不对", e) { IsNetworkFailure = e.IsNetworkFailure };
        }
        catch (EndOfStreamException e) { throw new RemoteSessionException("远端关闭了连接", e) { IsNetworkFailure = true }; }
        catch (Exception e) when (e is IOException or SocketException)
        {
            throw new RemoteSessionException("网络错误：" + e.Message, e) { IsNetworkFailure = true };
        }
        finally { if (_tunnel is { } tunnel) await Task.Run(tunnel.Dispose, CancellationToken.None); } // 关闭要等一小会儿，不占用界面线程
    }

    protected abstract Task RunCoreAsync(CancellationToken cancellationToken);

    protected async Task<TcpClient> ConnectTcpAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (Gateway is not null)
        {
            // 换一种方式重连时还用同一个通道；RDP 换到另一台电脑时，目标也还是这一台
            _tunnel ??= await SshTunnel.OpenAsync(Gateway.Target, "SSH 服务器", host, port, Gateway.Identity, cancellationToken);
            _tunnel.ForgetError();
            (host, port) = ("127.0.0.1", _tunnel.Port);
        }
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
