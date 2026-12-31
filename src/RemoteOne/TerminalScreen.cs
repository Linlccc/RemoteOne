using AwA.Arc.Terminal;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>显示一个 <see cref="Terminal"/> 并转发输入。换会话时由父组件用 key 重建。</summary>
/// <param name="shortcut">先看看是不是程序自己的快捷键，返回 true 时不发给远端。</param>
/// <param name="takesFocus">出现时要不要拿键盘焦点；分屏时只有一个可以。</param>
public sealed partial class TerminalScreen(
    Terminal terminal, State<int> fontSize, Action<TerminalScreen>? mounted = null, Func<KeyEvent, bool>? shortcut = null,
    Func<bool>? takesFocus = null) : Component
{
    // 各系统自带的等宽字体，用找到的第一个
    const string Fonts = "ui-monospace, SFMono-Regular, Menlo, Cascadia Mono, Consolas, DejaVu Sans Mono, Liberation Mono, monospace";

    TerminalView? _view;

    // 控件的外框靠 Arc 主题的类撑开。那套主题会改动整个界面的样式，所以不注册它，直接写在这里
    TerminalView CreateView() => new()
    {
        Backend = terminal.Screen,
        FillContainer = true,
        ShowBorder = false,
        FontFamily = Fonts,
        FontSize = fontSize.Value,
        ForwardBackendOutput = true,
        AllowOsc52ClipboardWrite = false, // 远端程序不能悄悄改写本机剪贴板
        OnData = terminal.Session.Write,
        OnViewportSizeChanged = terminal.Resize,
        Rest = new() { ["style"] = "display:flex; flex-direction:column; width:100%; height:100%; min-width:0; min-height:0; overflow:hidden" },
    };

    protected override Node Build()
    {
        var view = CreateView();
        _view ??= view; // 之后再创建的只是用来更新属性，显示着的一直是第一个
        return new Div
        {
            Style = "width:100%; height:100%",
            OnKeyDownCapture = FilterKey,
            Children = [view],
        };
    }

    /// <summary>
    /// AwAUI.Arc.Terminal 0.3.11 会把空格标记成已处理却不发送，系统也就不再把它当文字提交，结果空格全部丢失。
    /// 不让控件看到这个按键，空格就和其他字符走一样的路。
    /// </summary>
    void FilterKey(KeyEvent e)
    {
        if (shortcut?.Invoke(e) == true)
        {
            e.PreventDefault();
            e.StopPropagation();
        }
        else if (e.Key == " " && (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0) e.StopPropagation();
    }

    /// <summary>让键盘输入回到远端。</summary>
    public void Focus() => _view?.FocusTerminal();

    /// <summary>像从剪贴板粘贴那样输入。</summary>
    public void Paste(string text) => _view?.PasteText(text);

    protected override void OnMount()
    {
        terminal.Session.EventRaised += OnSessionEvent;
        mounted?.Invoke(this);
        if (takesFocus?.Invoke() != false) Focus();
    }

    protected override void OnUnmount() => terminal.Session.EventRaised -= OnSessionEvent;

    /// <summary>确认指纹时焦点在对话框上，连上后要能直接打字。</summary>
    void OnSessionEvent(SessionEvent e)
    {
        if (e is SessionConnected) Root?.Host?.Dispatcher?.Post(() => { if (takesFocus?.Invoke() != false) Focus(); });
    }
}
