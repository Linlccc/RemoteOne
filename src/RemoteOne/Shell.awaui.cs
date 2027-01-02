using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>主窗口里除了会话还能看的页面。</summary>
internal enum Page { Wall, Settings }

/// <summary>要用户做决定的卡片。</summary>
internal sealed record Question(Func<Shell, Node> Content);

/// <summary>
/// 一个窗口：左边是轨道（主页、正在用的会话和它们的工具），其余全部留给画面。
/// 设备、账户和偏好在 <see cref="RemoteOne.Workspace"/> 里，各个窗口共用。独立窗口没有主页。
/// </summary>
public sealed partial class Shell
{
    /// <summary>轨道的宽度，远程画面的尺寸要减去它。</summary>
    internal const int RailWidth = 88;

    readonly State<List<LiveSession>> _live = new([]);
    readonly State<LiveSession?> _active = new(null);
    readonly State<Page?> _page = new(null); // 为 null 时显示会话；没有会话时显示设备墙
    readonly State<Guid?> _inspected = new(null);
    readonly State<Question?> _question = new(null);
    readonly State<bool> _fullScreen = new(false), _showRail = new(false), _showControls = new(false);
    readonly State<Thickness> _insets = new(Thickness.Zero);
    IDisposable? _appearance, _dropTarget;

    public Shell(Workspace workspace)
    {
        Workspace = workspace;
        _hover = new(() => Root?.Host?.Dispatcher);
    }

    internal Workspace Workspace { get; }

    /// <summary>主窗口，里面有设备墙。关掉它会结束整个程序。</summary>
    public bool IsMain { get; init; } = true;

    /// <summary>让用户选择保存位置（参数是建议的文件名），取消时返回 null。为 null 时用框架自带的保存面板。</summary>
    public Func<string, Task<string?>>? PickSavePath { get; set; }

    /// <summary>开始拖服务器上的文件，拖完时完成；null 表示这个系统上只能在自己的窗口之间拖。</summary>
    public Func<IReadOnlyList<DraggedFile>, Element, Task<DragDropEffects>>? StartFileDrag { get; set; }

    internal List<LiveSession> Live => _live.Value;

    /// <summary>键盘和工具对着的会话，不一定正显示着。</summary>
    internal LiveSession? Active => _active.Value;

    /// <summary>正显示着的会话；在看设备墙或设置时为 null。</summary>
    internal LiveSession? Shown => _page.Value is null ? _active.Value : null;

    internal Page? ShownPage => Shown is not null ? null : _page.Value ?? Page.Wall;

    /// <summary>画面铺满整个屏幕，轨道收起来，鼠标推到左边缘时滑出。</summary>
    bool IsImmersive => _fullScreen.Value && Shown is not null;

    /// <summary>Mac 的窗口按钮放在轨道最上面，给它们留出位置。</summary>
    internal float TopInset => _insets.Value.Left > 0 ? 40 : 10;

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
        foreach (var session in _live.Value) session.Disconnect();
        Workspace.Windows.Value = [.. Workspace.Windows.Value.Where(p => p != this)];
    }

    void OnInsetsChanged(Window window) => _insets.Value = window.TitleBarInsets;

    void ApplyTheme()
    {
        if (Root?.Host is not { } host) return;
        var mode = Workspace.Preferences.Appearance;
        AppTheme.Use(AppTheme.IsDark(mode, host), AppTheme.ReducesMotion(host), Workspace.Preferences.Accent);
        foreach (var shell in Workspace.Windows.Value.Append(this))
            if (shell.HostWindow is { } window) window.Theme = mode switch { AppearanceMode.Light => WindowTheme.Light, AppearanceMode.Dark => WindowTheme.Dark, _ => WindowTheme.System };
    }

    internal void SetAppearance(Func<Preferences, Preferences> change)
    {
        Workspace.Prefer(change);
        ApplyTheme();
    }

    // ---------------------------------------------------------------- 看哪里

    internal void Show(Page page)
    {
        CloseFinder();
        CloseControls();
        _inspected.Value = null;
        if (Shown is { } left) left.IsActive = false;
        _page.Value = page;
    }

    internal Guid? Inspected => _inspected.Value;

    /// <summary>在右边打开设备的详情；null 表示关上。</summary>
    internal void Inspect(Guid? device)
    {
        CloseFinder();
        CloseControls();
        _inspected.Value = device;
        if (device is null) FocusLater();
    }

    internal void Ask(Func<Shell, Node> content) => _question.Value = new(content);

    internal void CloseQuestion() => _question.Value = null;

    internal bool IsAsking => _question.Value is not null;

    // ---------------------------------------------------------------- 打开和关闭

    /// <summary>画面大概会有多大，连接时先告诉远端。</summary>
    (int Width, int Height) ScreenSize()
    {
        var viewport = Root!.RootElement.GetBoundingClientRect();
        return ((int)viewport.Width - (_fullScreen.Value ? 0 : RailWidth), (int)viewport.Height);
    }

    /// <summary>用某种方式进入设备：已经开着就切过去，命令行例外，可以开很多个。</summary>
    /// <param name="another">已经开着也再开一个。</param>
    internal LiveSession? Open(Device device, Way? way = null, bool another = false)
    {
        CloseFinder();
        if ((way ?? device.DefaultWay) is not { } chosen)
        {
            Inspect(device.Id);
            return null;
        }
        if (!another && Workspace.Live.LastOrDefault(s => s.Device.Id == device.Id && s.Way == chosen) is { } open)
        {
            var shell = Workspace.Windows.Value.Find(p => p.Live.Contains(open))!; // 可能在独立窗口里
            shell.Activate(open);
            if (shell != this) shell.BringToFront();
            if (open.Phase == LivePhase.Ended) open.Connect();
            return open;
        }
        var session = NewSession(device, chosen);
        _live.Value = [.. _live.Value, session];
        Activate(session);
        session.Connect();
        return session;
    }

    LiveSession NewSession(Device device, Way way)
    {
        var host = Root!.Host!;
        var session = new LiveSession(Workspace, device, way, host, host.Dispatcher!, ScreenSize);
        Own(session);
        return session;
    }

    void Own(LiveSession session)
    {
        session.Host = Root!.Host!;
        session.Ended -= Close;
        session.Ended += Close;
        session.OpenFilesBeside = from =>
        {
            if (Workspace.Live.FirstOrDefault(s => s.Device.Id == from.Device.Id && s.Way == Way.Files) is { } files)
            {
                if (files.Phase == LivePhase.Ended) files.Connect();
                return files;
            }
            files = NewSession(from.Device, Way.Files);
            _live.Value = [.. _live.Value, files]; // 在后台开，不打断正在看的
            files.Connect();
            return files;
        };
    }

    internal void BringToFront() => HostWindow?.Activate();

    /// <summary>显示这个会话，其余的在后台继续。</summary>
    internal void Activate(LiveSession session)
    {
        _inspected.Value = null;
        CloseControls();
        if (_active.Value == session && _page.Value is null)
        {
            session.FocusRemote();
            return;
        }
        bool visible = Shown is { } shown && LayoutOf(shown).Items.Contains(session);
        if (_active.Value is { } previous) previous.IsActive = false;
        if (_searching.Value) CloseSearch();
        (_active.Value, _page.Value) = (session, null);
        session.IsActive = true;
        ShowTitle();
        // 已经显示着的不会重新出现，焦点要自己给；点在画面里切过来时，点到什么就由什么拿焦点
        if (visible) Root?.Host?.Dispatcher?.Post(() => { if (Shown == session && !_clickedPane) session.FocusRemote(); });
    }

    internal void Close(LiveSession session)
    {
        if (!_live.Value.Contains(session)) return; // 用户已经关掉，这是会话随后的结束通知
        Take(session);
        session.Disconnect();
        CloseIfEmpty();
    }

    /// <summary>界面更新完以后，如果没有开着别的东西，就让键盘回到远端。</summary>
    internal void FocusLater() => Root?.Host?.Dispatcher?.Post(() =>
    {
        if (_question.Value is null && !_searching.Value && !_finding.Value && !_showControls.Value && _inspected.Value is null) Shown?.FocusRemote();
    });

    // ---------------------------------------------------------------- 全屏

    int _railChange;

    void OnWindowStateChanged(WindowState state)
    {
        _fullScreen.Value = state == WindowState.FullScreen;
        _showRail.Value = false;
    }

    internal bool IsFullScreen => _fullScreen.Value;

    internal void ToggleFullScreen()
    {
        if (HostWindow is { } window) window.WindowState = window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
    }

    /// <summary>鼠标只是路过时不打扰，停一下才滑出来。</summary>
    async void ShowRailLater(bool show, int delay)
    {
        int change = ++_railChange;
        await Task.Delay(delay);
        Root?.Host?.Dispatcher?.Post(() =>
        {
            if (change != _railChange) return;
            if (!show && (_showControls.Value || _dragging.Value is not null)) ShowRailLater(false, delay);
            else _showRail.Value = show;
        });
    }

    internal void KeepRail() => _railChange++;

    internal void HideRailLater()
    {
        if (IsImmersive) ShowRailLater(false, 700);
    }

    // ---------------------------------------------------------------- 控制中心

    internal bool HasControls => _showControls.Value;

    internal void ToggleControls() => _showControls.Value = !_showControls.Value;

    internal void CloseControls() => _showControls.Value = false;
}
