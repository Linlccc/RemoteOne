using AwA.Arc.Terminal;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>显示一个 <see cref="Terminal"/> 并转发输入。换会话时由父组件用 key 重建。</summary>
/// <param name="shortcut">先看看是不是程序自己的快捷键，返回 true 时不发给远端。</param>
/// <param name="takesFocus">出现时要不要拿键盘焦点；分屏时只有一个可以。</param>
/// <param name="write">把用户的输入交给谁；null 表示直接发给这个会话。</param>
public sealed partial class TerminalScreen(
    Terminal terminal, State<int> fontSize, Action<TerminalScreen>? mounted = null, Func<KeyEvent, bool>? shortcut = null,
    Func<bool>? takesFocus = null, State<TerminalLook>? look = null, Action<byte[]>? write = null) : Component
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
        FontFamily = look?.Value.Font is { Length: > 0 } font ? $"{font}, {Fonts}" : Fonts,
        FontSize = fontSize.Value,
        ForwardBackendOutput = true,
        AllowOsc52ClipboardWrite = false, // 远端程序不能悄悄改写本机剪贴板
        OnData = Send,
        OnLinkClick = OpenLink,
        OnViewportSizeChanged = terminal.Resize,
        Rest = new() { ["style"] = "display:flex; flex-direction:column; width:100%; height:100%; min-width:0; min-height:0; overflow:hidden" },
    };

    void Send(byte[] input)
    {
        if (write is null || terminal.IsFeeding) terminal.Session.Write(input);
        else write(input);
    }

    readonly Ref<Element> _area = new();
    bool _opensLinks;

    /// <summary>按住 Ctrl（Mac 上是 ⌘）点网址才打开，免得点一下命令行就跳到远端指定的网页。</summary>
    void OnPointerDown(PointerEvent e) =>
        _opensLinks = e.Button == PointerButtons.Left && (e.Modifiers & (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)) != 0;

    void OnPointerUp(PointerEvent e)
    {
        CopySelection();
        // 控件只认得远端专门标出的链接（会调用 OpenLink），文字里的网址要自己找
        if (!_opensLinks || _view is not { } view || _area.Current is not { } area) return;
        var (box, cell, frame) = (area.GetBoundingClientRect(), view.Metrics, terminal.Screen.CaptureFrame());
        int column = (int)((e.Position.X - box.X - view.Padding) / cell.CellWidth), row = (int)((e.Position.Y - box.Y - view.Padding) / cell.CellHeight);
        if (FindUrl(frame, row, column) is { } url) OpenLink(url);
    }

    /// <summary>这个位置上的网址，折到几行的接起来；没有时返回 null。</summary>
    internal static string? FindUrl(FrameSnapshot frame, int row, int column)
    {
        if ((uint)row >= (uint)frame.Rows.Length || (uint)column >= (uint)frame.Columns) return null;
        int first = row, last = row;
        while (first > 0 && Continues(first - 1)) first--;
        while (last < frame.Rows.Length - 1 && Continues(last)) last++;
        var text = new System.Text.StringBuilder();
        int at = -1;
        for (int y = first; y <= last; y++)
            for (int x = 0; x < frame.Columns; x++)
            {
                if (y == row && x == column) at = text.Length;
                string? cell = frame.Rows[y].TextAt(x);
                text.Append(string.IsNullOrEmpty(cell) ? " " : cell);
            }
        foreach (System.Text.RegularExpressions.Match match in WebAddress().Matches(text.ToString()))
            if (at >= match.Index && at < match.Index + match.Length) return match.Value;
        return null;

        bool Continues(int y) => frame.Rows[y].Flags.HasFlag(RowFlags.SoftWrapped);
    }

    /// <summary>遇到空白、引号、括号和中文就结束，末尾的标点不算。</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"https?://[A-Za-z0-9\-._~:/?#@!$&*+,;=%\[\]]*[A-Za-z0-9\-_~/#@$&*+=%]")]
    private static partial System.Text.RegularExpressions.Regex WebAddress();

    /// <summary>网址是远端给的，只交给浏览器打开，不打开文件或别的程序。</summary>
    async void OpenLink(string link)
    {
        if (!_opensLinks) return;
        _opensLinks = false;
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { await Root!.Host!.Platform.Launcher.LaunchUriAsync(uri); }
        catch (Exception) { } // 没有浏览器可用
    }

    /// <summary>松开鼠标时选区已经定下来，但控件可能在这之后才处理，所以排到后面再看。</summary>
    void CopySelection() => Root?.Host?.Dispatcher?.Post(async () =>
    {
        if (look?.Value.CopyOnSelect != true || _view is not { } view || string.IsNullOrEmpty(terminal.Screen.GetSelectedText(TextFormat.Plain))) return;
        try { await view.CopySelectionAsync(); }
        catch (Exception) { }
    });

    protected override Node Build()
    {
        if (look is not null) terminal.Apply(look.Value);
        var view = CreateView();
        _view ??= view; // 之后再创建的只是用来更新属性，显示着的一直是第一个
        return new Div
        {
            Style = "width:100%; height:100%",
            OnKeyDownCapture = FilterKey,
            Ref = _area,
            OnPointerDownCapture = OnPointerDown,
            OnPointerUpCapture = OnPointerUp,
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
