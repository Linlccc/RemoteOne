using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Ui;

namespace RemoteOne;

/// <summary>快捷键在各个系统上的写法。</summary>
internal static class Shortcuts
{
    static readonly bool s_mac = OperatingSystem.IsMacOS();

    public static readonly string Find = s_mac ? "⌘K" : "Ctrl+K", Anywhere = s_mac ? "⌃⌥" : "Ctrl+Alt+",
        Search = s_mac ? "⌘F" : "Ctrl+Shift+F", Details = s_mac ? "⌘↵" : "Ctrl+Enter", Enter = s_mac ? "↵" : "Enter";

    /// <summary>设置页里的说明。</summary>
    public static List<(string Keys, string What)> All =>
    [
        (Find, s_mac ? "找任何东西：设备、会话、命令。远程画面里用下面那个" : "找任何东西，在主页上用"),
        (Anywhere + "K", "找任何东西，随时可用"),
        (Anywhere + "H", "回到主页，再按一次回到刚才的会话"),
        (Anywhere + (s_mac ? "↑ ↓" : "↑ / ↓"), "换到上一个或下一个会话"),
        (Anywhere + "J", "打开控制中心"),
        (Anywhere + Enter, "进入或退出全屏"),
        .. s_mac ? [("⌘1 – ⌘9", "换到第几个会话，不在远程桌面里时可用"), ("⌘W", "关闭会话，不在远程桌面里时可用")] : Array.Empty<(string, string)>(),
        ("↑ ↓ ← →", "在主页上选设备"),
        (Enter, "打开选中的设备"),
        (Details, "看选中设备的详情"),
        (Search, "在命令行里查找"),
        (s_mac ? "⌘+、⌘-" : "Ctrl++、Ctrl+-", "调整命令行的字号"),
    ];
}

/// <summary>快捷键，以及对着当前会话的各种操作。</summary>
public sealed partial class Shell
{
    readonly State<bool> _finding = new(false);

    internal void OpenFinder()
    {
        if (_question.Value is not null) return;
        CloseControls();
        _finding.Value = true;
    }

    internal void CloseFinder() => _finding.Value = false;

    void OnPreviewKey(KeyEvent e)
    {
        if (!CancelDrag(e) && !RunShortcut(e)) return;
        e.PreventDefault();
        e.StopPropagation();
    }

    /// <summary>按键要先留给远端：看着远程桌面时只认 Ctrl+Alt 开头的，命令行和文件里再加上它们用不到的 Command。</summary>
    bool RunShortcut(KeyEvent e)
    {
        if (_question.Value is not null) return false;
        if (e.Key == "Escape" && _showControls.Value)
        {
            CloseControls();
            return true;
        }
        var modifiers = e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta | KeyModifiers.Shift);
        if (modifiers == (KeyModifiers.Control | KeyModifiers.Alt))
            switch (e.PhysicalKey)
            {
                case PhysicalKey.KeyK: ToggleFinder(); return true;
                case PhysicalKey.KeyH: GoHomeOrBack(); return true;
                case PhysicalKey.KeyJ when Shown?.Phase == LivePhase.Live: ToggleControls(); return true;
                case PhysicalKey.ArrowUp: Step(-1); return true;
                case PhysicalKey.ArrowDown: Step(1); return true;
                case PhysicalKey.Enter: ToggleFullScreen(); return true;
                default: return false;
            }

        bool mac = OperatingSystem.IsMacOS();
        if (modifiers != (mac ? KeyModifiers.Meta : KeyModifiers.Control)) return false;
        if (Shown is { } shown && !_finding.Value && (!mac || shown.Session is DesktopSession)) return false;
        if (e.PhysicalKey is >= PhysicalKey.Digit1 and <= PhysicalKey.Digit9 && mac)
        {
            int index = e.PhysicalKey - PhysicalKey.Digit1;
            if (index < _live.Value.Count) Activate(_live.Value[index]);
            return true;
        }
        switch (e.PhysicalKey)
        {
            case PhysicalKey.KeyK: ToggleFinder(); return true;
            case PhysicalKey.KeyW when mac && Shown is { } session: Close(session); return true;
            case PhysicalKey.Comma when IsMain: Show(Page.Settings); return true;
            default: return false;
        }
    }

    void ToggleFinder()
    {
        if (_finding.Value) CloseFinder();
        else OpenFinder();
    }

    void GoHomeOrBack()
    {
        if (Shown is null && _active.Value is { } last) Activate(last);
        else if (IsMain) Show(Page.Wall);
    }

    /// <summary>到头后绕回来。</summary>
    void Step(int by)
    {
        if (_live.Value.Count == 0) return;
        int index = _active.Value is { } active ? _live.Value.IndexOf(active) : 0;
        Activate(Shown is null && _active.Value is { } last ? last : _live.Value[(index + by + _live.Value.Count) % _live.Value.Count]);
    }

    // ---------------------------------------------------------------- 远程桌面

    /// <summary>本机系统会先截住、只能从控制中心发过去的组合键。</summary>
    internal static (string Id, string Label, (string Code, string Key)[] Keys)[] SpecialKeysOf(Device device) => device.System == SystemKind.Mac ? s_macKeys : s_keys;

    static readonly (string Id, string Label, (string Code, string Key)[] Keys)[] s_macKeys =
    [
        ("spotlight", "⌘ 空格", [("MetaLeft", "Meta"), ("Space", " ")]),
        ("cmd-tab", "⌘ Tab", [("MetaLeft", "Meta"), ("Tab", "Tab")]),
        ("cmd-q", "⌘ Q", [("MetaLeft", "Meta"), ("KeyQ", "q")]),
        ("cmd-h", "⌘ H", [("MetaLeft", "Meta"), ("KeyH", "h")]),
        ("force-quit", "⌥⌘ Esc", [("AltLeft", "Alt"), ("MetaLeft", "Meta"), ("Escape", "Escape")]),
        ("lock", "⌃⌘ Q 锁屏", [("ControlLeft", "Control"), ("MetaLeft", "Meta"), ("KeyQ", "q")]),
        ("mission-control", "⌃ ↑", [("ControlLeft", "Control"), ("ArrowUp", "ArrowUp")]),
    ];

    static readonly (string Id, string Label, (string Code, string Key)[] Keys)[] s_keys =
    [
        ("ctrl-alt-del", "Ctrl+Alt+Del", [("ControlLeft", "Control"), ("AltLeft", "Alt"), ("Delete", "Delete")]),
        ("win", "Win", [("MetaLeft", "Meta")]),
        ("win-r", "Win+R", [("MetaLeft", "Meta"), ("KeyR", "r")]),
        ("win-l", "Win+L", [("MetaLeft", "Meta"), ("KeyL", "l")]),
        ("alt-tab", "Alt+Tab", [("AltLeft", "Alt"), ("Tab", "Tab")]),
        ("alt-f4", "Alt+F4", [("AltLeft", "Alt"), ("F4", "F4")]),
        ("ctrl-shift-esc", "Ctrl+Shift+Esc", [("ControlLeft", "Control"), ("ShiftLeft", "Shift"), ("Escape", "Escape")]),
        ("print-screen", "Print Screen", [("PrintScreen", "PrintScreen")]),
    ];

    /// <summary>发送后把焦点还给画面，用户可以接着打字（例如 Win+R 之后）。</summary>
    internal void SendKeys(DesktopSession session, (string Code, string Key)[] keys)
    {
        foreach (var (code, key) in keys) session.SendKey(new(code, key, true));
        foreach (var (code, key) in keys.Reverse()) session.SendKey(new(code, key, false));
        Shown?.FocusRemote();
    }

    internal async void SaveScreenshot(LiveSession session)
    {
        try
        {
            if (session.Screen is not { } screen || await screen.CaptureAsync() is not { } png) return;
            if (await SaveFileAsync(FileName($"{session.Title} {DateTime.Now:yyyy-MM-dd HH.mm.ss}") + ".png", "png", () => png) is { } saved) Workspace.Tell($"截图已保存为 {saved}");
        }
        catch (Exception e) { Workspace.Warn("截图没有保存", e.Message); } // async void：不能让程序退出
    }

    // ---------------------------------------------------------------- 命令行：同时输入、查找、字号

    readonly State<bool> _broadcast = new(false), _searching = new(false);
    readonly State<string> _terminalSearch = new("");
    readonly State<int> _searchStep = new(0); // 结果的序号在终端里，换了一个后用它触发重画

    internal void ToggleBroadcast() => _broadcast.Value = !_broadcast.Value;

    /// <summary>分屏里的其他命令行也收到同样的输入。</summary>
    internal bool Broadcasts(LiveSession session) => _broadcast.Value && session.Terminal is not null && CanBroadcast(session);

    internal bool CanBroadcast(LiveSession session) => LayoutOf(session).Items.Count(t => t.Terminal is not null) > 1;

    internal void SendInput(LiveSession session, byte[] input)
    {
        if (!Broadcasts(session)) { session.Terminal?.Session.Write(input); return; }
        foreach (var other in LayoutOf(session).Items) other.Terminal?.Session.Write(input);
    }

    internal void RunSnippet(LiveSession session, Snippet snippet)
    {
        SendInput(session, System.Text.Encoding.UTF8.GetBytes(snippet.Command.ReplaceLineEndings("\r") + "\r"));
        session.FocusRemote();
    }

    /// <summary>命令行里的快捷键：Mac 用 Command，其他系统用 Ctrl（查找要加 Shift，因为 Ctrl+F 是命令行自己的按键）。</summary>
    internal bool TerminalShortcut(KeyEvent e)
    {
        var modifiers = e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta | KeyModifiers.Shift);
        var main = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if ((modifiers & ~KeyModifiers.Shift) != main) return false;
        switch (e.Key.ToLowerInvariant())
        {
            case "f" when OperatingSystem.IsMacOS() ? modifiers == main : modifiers == (main | KeyModifiers.Shift): OpenSearch(); return true;
            case "=" or "+": Workspace.SetFontSize(Workspace.FontSize + 1); return true;
            case "-" when modifiers == main: Workspace.SetFontSize(Workspace.FontSize - 1); return true;
            case "0" when modifiers == main: Workspace.SetFontSize(Workspace.DefaultFontSize); return true;
            default: return false;
        }
    }

    internal bool Searching => _searching.Value;
    internal string SearchText => _terminalSearch.Value;

    internal void OpenSearch() => _searching.Value = true;

    internal void CloseSearch()
    {
        _searching.Value = false;
        _terminalSearch.Value = "";
        foreach (var session in _live.Value) session.Terminal?.Screen.Search("");
        Shown?.FocusRemote();
    }

    internal void SearchTerminal(string text)
    {
        _terminalSearch.Value = text;
        _active.Value?.Terminal?.Screen.Search(text);
        _searchStep.Value++;
    }

    internal void NextResult(bool forward)
    {
        if (_active.Value?.Terminal?.Screen is not { } screen) return;
        if (forward) screen.NextMatch(); else screen.PreviousMatch();
        _searchStep.Value++;
    }

    internal void SearchKey(KeyEvent e)
    {
        if (e.Key == "Escape") CloseSearch();
        else if (e.Key == "Enter") NextResult(forward: (e.Modifiers & KeyModifiers.Shift) != 0);
        else return;
        e.PreventDefault();
    }

    internal string SearchCount(Terminal terminal)
    {
        _ = _searchStep.Value;
        if (_terminalSearch.Value.Length == 0) return "";
        return terminal.Screen.CaptureFrame().Search is { TotalMatches: > 0 } found
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(found.SelectedIndex ?? 0) + 1} / {found.TotalMatches}") : "没有找到";
    }
}
