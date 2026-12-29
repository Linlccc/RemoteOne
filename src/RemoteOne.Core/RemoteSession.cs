using System.Net.Sockets;

namespace RemoteOne.Core;

public sealed class RemoteSessionException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>网络原因造成，稍后重试可能成功；登录失败、证书不受信任等不算。</summary>
    public bool IsNetworkFailure { get; init; }
}

public sealed record Credentials(string Username, string Password, string Domain = "");

public sealed record CertificatePrompt(string Endpoint, string Subject, string Fingerprint, bool Changed);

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

public abstract class RemoteSession(PixelOrder order)
{
    protected static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    public RemoteFramebuffer Framebuffer { get; } = new(order);

    public event Action<SessionEvent>? EventRaised;

    /// <summary>远端当前的光标，供中途才开始显示画面的界面取用。</summary>
    public CursorImage? Cursor { get; private set; }

    protected void Raise(SessionEvent e)
    {
        if (e is CursorChanged cursor) Cursor = cursor.Image;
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
        catch (EndOfStreamException e) { throw new RemoteSessionException("远端关闭了连接", e) { IsNetworkFailure = true }; }
        catch (Exception e) when (e is IOException or SocketException)
        {
            throw new RemoteSessionException("网络错误：" + e.Message, e) { IsNetworkFailure = true };
        }
    }

    protected abstract Task RunCoreAsync(CancellationToken cancellationToken);

    // 以下输入方法不阻塞，可在界面线程调用；连接就绪之前的输入被忽略。
    public abstract void SendPointer(int x, int y, RemoteButtons buttons);

    /// <summary>滚轮，单位是 1/120 格；正值为向上 / 向右。</summary>
    public abstract void SendWheel(int x, int y, int horizontal, int vertical);

    public abstract void SendKey(KeyInput key);

    /// <summary>请求远端改用新的桌面尺寸（实际像素）和缩放比例（1 为 100%）；协议不支持时忽略。</summary>
    public virtual void RequestResize(int width, int height, float scale) { }

    /// <summary>
    /// 剪贴板文本是否由界面层经 <see cref="SendClipboardText"/> 和 <see cref="ClipboardReceived"/> 同步。
    /// RDP 直接对接系统剪贴板，不走这里。
    /// </summary>
    public virtual bool SyncsClipboardText => false;

    /// <summary>把本地剪贴板文本交给远端。</summary>
    public virtual void SendClipboardText(string text) { }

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
