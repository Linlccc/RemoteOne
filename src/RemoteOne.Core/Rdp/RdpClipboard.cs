using System.Threading.Channels;
using Devolutions.IronRdp;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// IronRDP 的系统剪贴板后端，双向同步文本、图片和（用户允许时的）文件，只在对方粘贴时才读取内容。
/// 系统接口要求在界面线程上创建、轮询和释放；取出的消息交给会话线程处理。
/// </summary>
public sealed class RdpClipboard : IDisposable
{
    /// <summary>调用 <see cref="Poll"/> 的间隔。</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    readonly Channel<ClipboardMessage> _messages = Channel.CreateUnbounded<ClipboardMessage>(new() { SingleReader = true });
    readonly Func<ClipboardMessage?> _next;
    readonly CliprdrBackendFactory _factory;
    readonly System.Action? _poll;
    readonly IDisposable _backend;
    readonly bool _transferFiles;
    bool _disposed;

    RdpClipboard(IDisposable backend, CliprdrBackendFactory factory, Func<ClipboardMessage?> next, bool transferFiles, System.Action? poll = null) =>
        (_backend, _factory, _next, _transferFiles, _poll) = (backend, factory, next, transferFiles, poll);

    /// <summary>系统剪贴板打不开时返回 null，此时会话照常进行，只是不同步。Linux 后端不支持文件。</summary>
    public static RdpClipboard? TryCreate(bool transferFiles)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var mac = MacCliprdr.New();
                return new(mac, mac.BackendFactory(), mac.NextClipboardMessage, transferFiles, mac.Poll);
            }
            if (OperatingSystem.IsWindows())
            {
                var windows = WinCliprdr.NewWithFileTransfer(transferFiles);
                return new(windows, windows.BackendFactory(), windows.NextClipboardMessage, transferFiles);
            }
            if (OperatingSystem.IsLinux())
            {
                var linux = LinuxCliprdr.New();
                return new(linux, linux.BackendFactory(), linux.NextClipboardMessage, transferFiles);
            }
        }
        catch (IronRdpException) { }
        return null;
    }

    internal ChannelReader<ClipboardMessage> Messages => _messages.Reader;

    internal Cliprdr BuildChannel() => _factory.BuildCliprdr();

    public void Poll()
    {
        if (_disposed) return;
        try
        {
            _poll?.Invoke();
            while (_next() is { } message)
            {
                // 用户没有允许时，列表和内容都要拦下，因为远端可以不等通告就直接索取内容
                bool exposesLocalFiles = message.MessageType is ClipboardMessageType.SendInitiateFileCopy or ClipboardMessageType.SendFileContentsResponse;
                if ((exposesLocalFiles && !_transferFiles) || !_messages.Writer.TryWrite(message)) message.Dispose();
            }
        }
        catch (IronRdpException) { } // 其他程序正占用剪贴板，下次再试
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _messages.Writer.TryComplete();
        while (_messages.Reader.TryRead(out var message)) message.Dispose();
        _backend.Dispose();
    }
}
