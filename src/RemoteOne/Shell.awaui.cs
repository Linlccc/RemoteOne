using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>
/// 一个窗口：上面是标签栏，下面是主页或远程画面，对话框和命令面板也由它显示。
/// 连接列表、凭证和设置在 <see cref="RemoteOne.Workspace"/> 里，各个窗口共用。独立窗口没有主页。
/// </summary>
public sealed partial class Shell
{
    /// <summary>标签栏的高度，远程画面的尺寸要减去它。</summary>
    internal const int StripHeight = 40;

    readonly State<List<SessionTab>> _tabs = new([]);
    readonly State<SessionTab?> _active = new(null);
    readonly State<bool> _fullScreen = new(false), _showBar = new(false);
    readonly State<Thickness> _insets = new(Thickness.Zero);
    IDisposable? _appearance, _dropTarget;

    public Shell(Workspace workspace)
    {
        Workspace = workspace;
        _hover = new(() => Root?.Host?.Dispatcher);
    }

    internal Workspace Workspace { get; }

    /// <summary>主窗口，里面有主页。关掉它会结束整个程序。</summary>
    public bool IsMain { get; init; } = true;

    /// <summary>让用户选择保存位置（参数是建议的文件名），取消时返回 null。为 null 时用框架自带的保存面板。</summary>
    public Func<string, Task<string?>>? PickSavePath { get; set; }

    /// <summary>开始拖服务器上的文件，拖完时完成；null 表示这个系统上只能在自己的窗口之间拖。</summary>
    public Func<IReadOnlyList<DraggedFile>, Element, Task<DragDropEffects>>? StartFileDrag { get; set; }

    internal List<SessionTab> Tabs => _tabs.Value;
    internal SessionTab? ActiveTab => _active.Value;

    /// <summary>内容铺满整个屏幕，标签栏收起来，由顶部的小条叫出。</summary>
    bool IsImmersive => _fullScreen.Value && _active.Value?.Session is not null;

    /// <summary>Mac 的窗口按钮和标签栏在同一行，给它们留出位置。</summary>
    // 系统的窗口按钮比标签栏正中略高，标签跟着往上一点
    string? StripStyle => _insets.Value.Left > 0 ? FormattableString.Invariant($"padding-left:{_insets.Value.Left + 8:0}px;padding-bottom:4px") : null;

    protected override void OnMount()
    {
        var host = Root!.Host!;
        host.WindowStateChanged += OnWindowStateChanged;
        ApplyTheme();
        if (IsMain) _appearance = AppTheme.Follow(host, ApplyTheme);
        if (OperatingSystem.IsMacOS()) MacFilePromises.Accept(host);
        if (OperatingSystem.IsWindows()) _dropTarget = WindowsDropTarget.Attach(host);
        Root.Input.PreviewKeyDown += OnPreviewKey;
        Root.Input.PreviewPointerDown += ClickPane;
        Root.Input.PreviewPointerUp += _ => { if (_ignoreClick) ForgetClickLater(); };
        if (HostWindow is { } window)
        {
            _insets.Value = window.TitleBarInsets;
            window.TitleBarInsetsChanged += OnInsetsChanged;
            if (IsMain) window.ClosingRequested += AskBeforeClosing;
        }
        if (!Workspace.Windows.Value.Contains(this)) Workspace.Windows.Value = [.. Workspace.Windows.Value, this];
        if (!IsMain) TakeOver();
    }

    protected override void OnUnmount()
    {
        if (Root?.Host is { } host) host.WindowStateChanged -= OnWindowStateChanged;
        if (HostWindow is { } window) window.TitleBarInsetsChanged -= OnInsetsChanged;
        _appearance?.Dispose();
        _dropTarget?.Dispose();
        _hover.Cancel();
        foreach (var tab in _tabs.Value) tab.Disconnect();
        Workspace.Windows.Value = [.. Workspace.Windows.Value.Where(p => p != this)];
    }

    void OnInsetsChanged(Window window) => _insets.Value = window.TitleBarInsets;

    void ApplyTheme()
    {
        if (Root?.Host is not { } host) return;
        var mode = Workspace.Settings.Appearance;
        AppTheme.Use(AppTheme.IsDark(mode, host), AppTheme.ReducesMotion(host));
        foreach (var shell in Workspace.Windows.Value.Append(this))
            if (shell.HostWindow is { } window) window.Theme = mode switch { AppearanceMode.Light => WindowTheme.Light, AppearanceMode.Dark => WindowTheme.Dark, _ => WindowTheme.System };
    }

    internal void SetAppearance(AppearanceMode mode)
    {
        Workspace.Change(s => s with { Appearance = mode });
        ApplyTheme();
    }

    // ---------------------------------------------------------------- 连接

    (int Width, int Height) ScreenSize()
    {
        var viewport = Root!.RootElement.GetBoundingClientRect();
        return ((int)viewport.Width, (int)viewport.Height - (_fullScreen.Value ? 0 : StripHeight));
    }

    /// <summary>打开列表里的电脑：已经连着就切过去；缺密码时只问密码。</summary>
    internal void Open(ConnectionProfile profile)
    {
        ClosePalette();
        if (Workspace.Tabs.LastOrDefault(t => t.Profile.Id == profile.Id) is { } tab)
        {
            var shell = Workspace.Windows.Value.Find(p => p.Tabs.Contains(tab))!; // 可能在独立窗口里
            if (tab.Session is not null)
            {
                shell.Activate(tab);
                if (shell != this) shell.BringToFront();
                return;
            }
            shell.Close(tab); // 断开的重新连一次，用现在保存的内容
        }
        if (Workspace.AsksFirst(profile)) { _dialog.Value = new PasswordRequest(profile); return; }
        try { Connect(profile, null, remember: false); }
        catch (NotReadyException e)
        {
            _dialog.Value = e.Missing == Missing.Settings ? new EditRequest(profile, Error: e.Message) : new PasswordRequest(profile, e.Message, e.Missing);
        }
    }

    /// <summary>缺什么时抛出 <see cref="NotReadyException"/>，由打开着的对话框说明。</summary>
    internal void Connect(ConnectionProfile profile, string? password, bool remember)
    {
        if (Root?.Host is not { Dispatcher: { } dispatcher } host) return;
        var login = Workspace.Prepare(profile, password, remember);
        profile = login.Profile;
        Workspace.Change(s => s with { LastUsed = new(s.LastUsed.Where(p => Workspace.Profiles.Exists(q => q.Id == p.Key))) { [profile.Id] = DateTimeOffset.Now } });
        CloseDialog();
        var tab = new SessionTab(profile, login.Credentials, host, dispatcher, Workspace.Trust, login.Jump,
            profile.FilesId is { } files ? () => Workspace.ResolveLink(files, "传文件用的连接") : null, () => Workspace.Settings.Terminal);
        Add(tab);
    }

    void Add(SessionTab tab)
    {
        Own(tab);
        _tabs.Value = [.. _tabs.Value, tab];
        Activate(tab);
        Reconnect(tab);
    }

    internal void Reconnect(SessionTab tab)
    {
        var (width, height) = ScreenSize();
        tab.Connect(width, height);
    }

    internal void BringToFront() => HostWindow?.Activate();

    /// <summary>用同样的登录方式再连一个，显示在新标签里。</summary>
    internal void Duplicate(SessionTab tab) => Add(tab.Duplicate());

    /// <summary>切换标签；null 表示回到主页，已有会话在后台继续。</summary>
    internal void Activate(SessionTab? tab)
    {
        if (ReferenceEquals(_active.Value, tab)) return;
        bool visible = tab is not null && _active.Value is { } shown && LayoutOf(shown).Items.Contains(tab);
        if (_active.Value is { } previous) previous.IsActive = false;
        if (_searching.Value) CloseSearch();
        _active.Value = tab;
        _tool.Value = Tool.None;
        if (tab is null) return;
        tab.IsActive = true;
        ShowTitle();
        // 已经显示着的不会重新出现，焦点要自己给；点在画面里切过来时，点到什么就由什么拿焦点
        if (visible) Root?.Host?.Dispatcher?.Post(() => { if (_active.Value == tab && !_clickedPane) tab.FocusRemote(); });
    }

    /// <summary>点标签：已经显示着时把键盘焦点给它。</summary>
    internal void SwitchTo(SessionTab tab)
    {
        if (tab == _active.Value) tab.FocusRemote();
        else Activate(tab);
    }

    internal void Close(SessionTab tab)
    {
        if (!_tabs.Value.Contains(tab)) return; // 用户已经关掉，这是会话随后的结束通知
        Take(tab);
        tab.Disconnect();
        CloseIfEmpty();
    }

    /// <summary>连接失败后修改这条连接，密码一并带回去。表单在主窗口里。</summary>
    internal void EditFailed(SessionTab tab)
    {
        var main = Workspace.Main;
        main.Activate(null);
        main._dialog.Value = new EditRequest(Workspace.Profiles.Find(p => p.Id == tab.Profile.Id) ?? tab.Profile, tab.Profile.CredentialId is null ? tab.Password : "");
        main.BringToFront();
        Close(tab);
    }

    // ---------------------------------------------------------------- 全屏

    int _barChange;
    bool _menuOpen;

    void OnWindowStateChanged(WindowState state)
    {
        _fullScreen.Value = state == WindowState.FullScreen;
        _showBar.Value = false;
    }

    internal bool IsFullScreen => _fullScreen.Value;

    internal void ToggleFullScreen()
    {
        if (HostWindow is { } window) window.WindowState = window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
    }

    /// <summary>顶部叫出了工具栏，它盖在画面上面。</summary>
    internal bool HasFloatingBar => IsImmersive && _showBar.Value;

    void ShowBar(bool show)
    {
        _barChange++;
        _showBar.Value = show;
        _active.Value?.FocusRemote();
    }

    /// <summary>鼠标只是路过时不打扰，停一下才展开。</summary>
    void ShowBarLater() => ChangeBarLater(true, 350);

    void HideBarLater() => ChangeBarLater(false, 900);

    void KeepBar() => _barChange++;

    async void ChangeBarLater(bool show, int delay)
    {
        int change = ++_barChange;
        await Task.Delay(delay);
        if (change == _barChange && !_menuOpen && Root is not null) Root.Host?.Dispatcher?.Post(() => { if (change == _barChange) _showBar.Value = show; });
    }

    /// <summary>菜单开着时工具栏不能收起；菜单关上后，键盘回到远端。</summary>
    internal void OnMenu(bool open)
    {
        _menuOpen = open;
        if (open) return;
        if (HasFloatingBar) HideBarLater();
        FocusLater();
    }

    /// <summary>界面更新完以后，如果没有开着别的东西，就让键盘回到远端。</summary>
    void FocusLater() =>
        Root?.Host?.Dispatcher?.Post(() => { if (_dialog.Value is null && !_searching.Value && !_palette.Value && _tool.Value == Tool.None) _active.Value?.FocusRemote(); });
}
