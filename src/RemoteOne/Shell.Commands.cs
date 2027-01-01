using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <param name="Password">填过的密码，连接失败后带回来。</param>
public sealed record EditRequest(ConnectionProfile Profile, string Password = "", string Error = "");
public sealed record PasswordRequest(ConnectionProfile Profile, string Error = "", Missing Missing = Missing.Password);
public sealed record NameRequest(string Title, string Value, Action<string> Done);
public sealed record ConfirmRequest(string Title, string Text, string Action, Action Run);
public sealed record ExportRequest(bool OnlyCredentials);
public sealed record UnlockRequest(List<(string Name, byte[] Content)> Files);
public sealed record SshConfigRequest(List<Core.Ssh.SshConfigHost> Hosts);

/// <summary>快捷键在各个系统上的写法。</summary>
internal static class Shortcuts
{
    static readonly bool s_mac = OperatingSystem.IsMacOS();

    public static readonly string Palette = s_mac ? "⌘K" : "Ctrl+K", Anywhere = s_mac ? "⌃⌥" : "Ctrl+Alt+",
        Find = s_mac ? "⌘F" : "Ctrl+Shift+F", Larger = s_mac ? "⌘+" : "Ctrl++", Smaller = s_mac ? "⌘-" : "Ctrl+-", New = s_mac ? "⌘N" : "Ctrl+N";

    /// <summary>设置页里的说明。</summary>
    public static List<(string Keys, string What)> All =>
    [
        (Palette, s_mac ? "打开命令面板；正在操作远程画面时用下面那个" : "打开命令面板，在主页上用"),
        (Anywhere + "K", "打开命令面板，随时可用"),
        (Anywhere + (s_mac ? "← →" : "← / →"), "切换到左边或右边的标签"),
        (Anywhere + (s_mac ? "↵" : "Enter"), "进入或退出全屏"),
        .. s_mac ? [("⌘1 – ⌘9", "切换到第几个标签，不在远程画面里时可用"), ("⌘W", "关闭标签，不在远程画面里时可用")] : Array.Empty<(string, string)>(),
        (New, "添加电脑，在主页上用"),
        (s_mac ? "⌘F" : "Ctrl+F", "搜索电脑，在主页上用"),
        (Find, "在命令行里查找"),
        ($"{Larger}、{Smaller}", "调整命令行的字号"),
    ];
}

/// <summary>快捷键、命令面板、对话框，以及会话的工具。</summary>
public sealed partial class Shell
{
    readonly State<object?> _dialog = new(null);
    readonly State<bool> _palette = new(false);

    internal void Show(object dialog)
    {
        ClosePalette();
        _dialog.Value = dialog;
    }

    internal void CloseDialog() => _dialog.Value = null;

    internal bool HasDialog => _dialog.Value is not null;

    internal void AddComputer(string group = "") =>
        Show(new EditRequest(new() { Port = ConnectionProfile.DefaultPort(RemoteProtocol.Rdp), Group = group }));

    internal void OpenPalette()
    {
        if (_dialog.Value is null) _palette.Value = true;
    }

    internal void ClosePalette() => _palette.Value = false;

    // ---------------------------------------------------------------- 快捷键

    void OnPreviewKey(KeyEvent e)
    {
        if (!CancelDrag(e) && !RunShortcut(e)) return;
        e.PreventDefault();
        e.StopPropagation();
    }

    /// <summary>按键要先留给远端：看着远程画面时只认 Ctrl+Alt 开头的，命令行里再加上它用不到的 Command。</summary>
    bool RunShortcut(KeyEvent e)
    {
        if (_dialog.Value is not null) return false;
        var modifiers = e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta | KeyModifiers.Shift);
        if (modifiers == (KeyModifiers.Control | KeyModifiers.Alt))
            switch (e.PhysicalKey)
            {
                case PhysicalKey.KeyK: TogglePalette(); return true;
                case PhysicalKey.ArrowLeft: Step(-1); return true;
                case PhysicalKey.ArrowRight: Step(1); return true;
                case PhysicalKey.Enter: ToggleFullScreen(); return true;
                default: return false;
            }

        bool mac = OperatingSystem.IsMacOS(), atHome = _active.Value is null;
        if (modifiers != (mac ? KeyModifiers.Meta : KeyModifiers.Control)) return false;
        if (!atHome && !_palette.Value && (!mac || _active.Value?.Session is DesktopSession)) return false;
        if (e.PhysicalKey is >= PhysicalKey.Digit1 and <= PhysicalKey.Digit9 && mac)
        {
            int index = e.PhysicalKey - PhysicalKey.Digit1;
            if (index < _tabs.Value.Count) SwitchTo(_tabs.Value[index]);
            return true;
        }
        switch (e.PhysicalKey)
        {
            case PhysicalKey.KeyK: TogglePalette(); return true;
            case PhysicalKey.KeyW when mac && _active.Value is { } tab: Close(tab); return true;
            case PhysicalKey.KeyN when atHome && IsMain: AddComputer(); return true;
            case PhysicalKey.KeyF when atHome && IsMain: Ui.Modal.Find(Root!.RootElement, "search")?.Focus(); return true;
            case PhysicalKey.Comma when IsMain: OpenSection(new(SectionKind.Settings)); return true;
            default: return false;
        }
    }

    void TogglePalette()
    {
        if (_palette.Value) ClosePalette();
        else OpenPalette();
    }

    /// <summary>主页算第一个，到头后绕回来。</summary>
    void Step(int by)
    {
        List<SessionTab?> all = [.. IsMain ? [null] : Array.Empty<SessionTab?>(), .. _tabs.Value];
        if (all.Count == 0) return;
        int index = (all.IndexOf(_active.Value) + by + all.Count) % all.Count;
        Activate(all[index]);
    }

    // ---------------------------------------------------------------- 主页显示什么

    readonly State<Section> _section = new(new(SectionKind.All));
    readonly State<string> _search = new("");

    internal Section Section => _section.Value;
    internal State<string> Search => _search;

    internal void OpenSection(Section section)
    {
        ClosePalette();
        _section.Value = section;
        _search.Value = "";
        Activate(null);
    }

    // ---------------------------------------------------------------- 会话的工具

    internal enum Tool { None, Snippets, Look }

    readonly State<Tool> _tool = new(Tool.None);

    /// <summary>命令行右上角打开着的小面板。</summary>
    internal Tool OpenTool => _tool.Value;

    internal void ShowTool(Tool tool)
    {
        _tool.Value = _tool.Value == tool ? Tool.None : tool;
        if (_tool.Value == Tool.None) _active.Value?.FocusRemote();
    }

    internal static readonly (string Id, string Label, (string Code, string Key)[] Keys)[] SpecialKeys =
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
        _active.Value?.FocusRemote();
    }

    internal List<ArcMenuItem> KeyMenu(SessionTab tab) => tab.Session is not DesktopSession session ? [] :
    [
        .. SpecialKeys.Select(k => new ArcMenuItem("key-" + k.Id, k.Label, OnClick: () => SendKeys(session, k.Keys))),
        ArcMenuItem.Separator("keys-line"),
        new("type-clipboard", "逐字输入剪贴板里的文字", OnClick: tab.TypeClipboard),
    ];

    internal List<ArcMenuItem> MoreMenu(SessionTab tab)
    {
        List<ArcMenuItem> items = [];
        if (tab.Session is DesktopSession)
        {
            items.Add(new("toggle-actual-size", tab.ActualSize.Value ? "缩放到窗口大小" : "按原始大小显示", Icon: Icons.ActualSize, OnClick: () => tab.ActualSize.Value = !tab.ActualSize.Value));
            items.Add(new("screenshot", "截图…", Icon: Icons.Camera, OnClick: () => SaveScreenshot(tab)));
            items.Add(new("toggle-info", tab.ShowsInfo.Value ? "隐藏连接信息" : "显示连接信息", Icon: Icons.Info, OnClick: () => tab.ShowsInfo.Value = !tab.ShowsInfo.Value));
        }
        else
        {
            items.Add(new("open-snippets", "常用命令", Icon: Icons.Snippets, OnClick: () => ShowTool(Tool.Snippets)));
            items.Add(new("open-look", "外观", Icon: Icons.Palette, OnClick: () => ShowTool(Tool.Look)));
            items.Add(new("font-larger", "放大文字", Shortcuts.Larger, OnClick: () => Workspace.SetFontSize(Workspace.FontSize + 1)));
            items.Add(new("font-smaller", "缩小文字", Shortcuts.Smaller, OnClick: () => Workspace.SetFontSize(Workspace.FontSize - 1)));
            if (CanBroadcast(tab)) items.Add(new("toggle-broadcast", _broadcast.Value ? "停止同时输入" : "同时输入到分屏里的命令行", Icon: Icons.Broadcast, OnClick: () => _broadcast.Value = !_broadcast.Value));
        }
        items.Add(ArcMenuItem.Separator("more-line"));
        items.AddRange(TabItems(tab));
        return items;
    }

    readonly State<SessionTab?> _menuTab = new(null);

    /// <summary>右键点的是哪个标签，由它自己先记下来。</summary>
    List<ArcMenuItem> TabMenu => _menuTab.Value is not { } tab || !_tabs.Value.Contains(tab) ? [] :
    [
        .. TabItems(tab),
        ArcMenuItem.Separator("tab-line"),
        new("close-others", "关闭其他标签", IsEnabled: _tabs.Value.Count > 1, OnClick: () => { foreach (var other in _tabs.Value.Where(t => t != tab).ToList()) Close(other); }),
        new("close-tab", "关闭", Icon: Icons.Close, OnClick: () => Close(tab)),
    ];

    List<ArcMenuItem> TabItems(SessionTab tab) =>
    [
        new("duplicate", "再开一个", Icon: Icons.Duplicate, IsEnabled: tab.Profile.Protocol != RemoteProtocol.Rdp, OnClick: () => Duplicate(tab)),
        new("detach", "在新窗口中显示", Icon: Icons.NewWindow, IsEnabled: OpenWindow is not null && (IsMain || _tabs.Value.Count > 1), OnClick: () => Detach(tab, null)),
        .. LayoutOf(tab).Items.Count > 1 ? [new ArcMenuItem("unsplit", "移出分屏", Icon: Icons.FullScreen, OnClick: () => Unsplit(tab))] : Array.Empty<ArcMenuItem>(),
    ];

    async void SaveScreenshot(SessionTab tab)
    {
        try
        {
            if (tab.Screen is not { } screen || await screen.CaptureAsync() is not { } png) return;
            if (await SaveFileAsync(FileName($"{tab.Profile.DisplayName} {DateTime.Now:yyyy-MM-dd HH.mm.ss}") + ".png", "png", () => png) is { } saved) Workspace.Tell($"截图已保存为 {saved}");
        }
        catch (Exception e) { Workspace.Warn("截图没有保存：" + e.Message); } // async void：不能让程序退出
    }

    // ---------------------------------------------------------------- 命令行：同时输入、查找、字号

    readonly State<bool> _broadcast = new(false), _searching = new(false);
    readonly State<string> _terminalSearch = new("");
    readonly State<int> _searchStep = new(0); // 结果的序号在终端里，换了一个后用它触发重画

    /// <summary>分屏里的其他命令行也收到同样的输入。</summary>
    internal bool Broadcasts(SessionTab tab) => _broadcast.Value && tab.Terminal is not null && CanBroadcast(tab);

    bool CanBroadcast(SessionTab tab) => LayoutOf(tab).Items.Count(t => t.Terminal is not null) > 1;

    internal void SendInput(SessionTab tab, byte[] input)
    {
        if (!Broadcasts(tab)) { tab.Terminal?.Session.Write(input); return; }
        foreach (var other in LayoutOf(tab).Items) other.Terminal?.Session.Write(input);
    }

    internal void RunSnippet(SessionTab tab, Snippet snippet)
    {
        SendInput(tab, System.Text.Encoding.UTF8.GetBytes(snippet.Command.ReplaceLineEndings("\r") + "\r"));
        tab.FocusRemote();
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
        foreach (var tab in _tabs.Value) tab.Terminal?.Screen.Search("");
        _active.Value?.FocusRemote();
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
