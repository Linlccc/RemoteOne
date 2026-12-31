using AwAUI.Threading;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>
/// 在系统剪贴板和会话之间同步文本。只在连接成功、切到这个标签和窗口重新激活时读取本地剪贴板：
/// 用户要在别处复制，就一定会切走再切回来，不需要一直轮询。
/// 除 <see cref="OnEvent"/> 外都在界面线程上运行。
/// </summary>
internal sealed class ClipboardTextSync : IDisposable
{
    readonly DesktopSession _session;
    readonly UIHost _host;
    readonly IDispatcher _dispatcher;
    readonly Func<bool> _isActive;
    string? _last; // 两端已经一致的文本，避免把刚收到的内容又发回去
    bool _connected, _disposed;

    /// <param name="connected">会话已经连上，不会再收到连接成功的通知。</param>
    public ClipboardTextSync(DesktopSession session, UIHost host, IDispatcher dispatcher, Func<bool> isActive, bool connected = false)
    {
        _connected = connected;
        (_session, _host, _dispatcher, _isActive) = (session, host, dispatcher, isActive);
        session.EventRaised += OnEvent;
        host.WindowActivated += OnActivated;
    }

    public void Dispose()
    {
        _disposed = true;
        _session.EventRaised -= OnEvent;
        _host.WindowActivated -= OnActivated;
    }

    void OnEvent(SessionEvent e)
    {
        if (e is SessionConnected)
            _dispatcher.Post(() => { _connected = true; Push(); });
        else if (e is ClipboardReceived received)
            _dispatcher.Post(() => Receive(received.Text));
    }

    void OnActivated(bool active)
    {
        if (active) Push();
    }

    /// <summary>本地剪贴板有新内容时发给远端；不是当前标签时什么也不做。</summary>
    public async void Push()
    {
        if (!_connected || !_isActive() || _disposed || _host.Window.Clipboard is not { } clipboard) return;
        try
        {
            if (await clipboard.GetTextAsync() is not { Length: > 0 } text || _disposed) return;
            text = text.ReplaceLineEndings("\n");
            if (text == _last) return;
            _last = text;
            _session.SendClipboardText(text);
        }
        catch (Exception) { } // async void：剪贴板暂时读不到不该让程序退出，下次激活再试
    }

    async void Receive(string text)
    {
        if (_disposed || text.Length == 0 || _host.Window.Clipboard is not { } clipboard) return;
        text = text.ReplaceLineEndings("\n");
        _last = text;
        try { await clipboard.SetTextAsync(text); }
        catch (Exception) { } // 同上
    }
}
