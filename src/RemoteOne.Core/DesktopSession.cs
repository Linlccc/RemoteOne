using System.Text;

namespace RemoteOne.Core;

/// <summary>有画面的会话：RDP 和 VNC。</summary>
public abstract class DesktopSession(PixelOrder order) : RemoteSession
{
    public RemoteFramebuffer Framebuffer { get; } = new(order);

    /// <summary>运行情况，供界面显示。</summary>
    public SessionMetrics Metrics { get; } = new();

    /// <summary>远端当前的光标，供中途才开始显示画面的界面取用。</summary>
    public CursorImage? Cursor { get; private set; }

    protected override void Raise(SessionEvent e)
    {
        if (e is CursorChanged cursor) Cursor = cursor.Image;
        base.Raise(e);
    }

    // 以下输入方法不阻塞，可在界面线程调用；连接就绪之前的输入被忽略。
    public abstract void SendPointer(int x, int y, RemoteButtons buttons);

    /// <summary>滚轮，单位是 1/120 格；正值为向上 / 向右。</summary>
    public abstract void SendWheel(int x, int y, int horizontal, int vertical);

    public abstract void SendKey(KeyInput key);

    /// <summary>直接输入一个字符，不管两边的键盘布局。用于不能粘贴的地方，例如登录界面。</summary>
    public abstract void SendCharacter(Rune character);

    /// <summary>请求远端改用新的桌面尺寸（实际像素）和缩放比例（1 为 100%）；协议不支持时忽略。</summary>
    public virtual void RequestResize(int width, int height, float scale) { }

    /// <summary>
    /// 剪贴板文本是否由界面层经 <see cref="SendClipboardText"/> 和 <see cref="ClipboardReceived"/> 同步。
    /// RDP 直接对接系统剪贴板，不走这里。
    /// </summary>
    public virtual bool SyncsClipboardText => false;

    /// <summary>把本地剪贴板文本交给远端。</summary>
    public virtual void SendClipboardText(string text) { }
}
