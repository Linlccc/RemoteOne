using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>
/// 分屏和独立窗口。独立窗口里也是一个 <see cref="MainPage"/>，只是没有主页：
/// 连接列表、凭证和设置都归主窗口，它通过 <see cref="Main"/> 去用。
/// </summary>
public sealed partial class MainPage
{
    // ---------------------------------------------------------------- 窗口

    /// <summary>独立窗口所属的主窗口；自己就是主窗口时为 null。</summary>
    internal MainPage? Main { get; private init; }

    /// <summary>打开一个独立窗口显示给出的页面；位置为 null 时由系统决定。为 null 时标签不能拖出窗口。</summary>
    public Action<MainPage, Point?>? OpenWindow { get; set; }

    readonly State<List<MainPage>> _windows = new([]);
    readonly State<bool> _confirmClose = new(false);

    MainPage Owner => Main ?? this;

    /// <summary>主窗口和所有独立窗口。</summary>
    internal List<MainPage> Pages => [Owner, .. Owner._windows.Value];

    internal State<int> FontSize => Owner._fontSize;

    /// <summary>关掉主窗口会结束整个程序，独立窗口里还有连接时先问一下。</summary>
    void AskBeforeClosing(WindowClosingEventArgs e)
    {
        if (e.IsProgrammatic || _windows.Value.Count == 0) return;
        e.Cancel = true;
        _confirmClose.Value = true;
    }

    void CloseEverything()
    {
        foreach (var page in _windows.Value) page.HostWindow?.Close();
        HostWindow?.Close();
    }

    /// <summary>放到一个新的窗口里。</summary>
    /// <param name="at">窗口左上角在屏幕上的位置。</param>
    internal void Detach(SessionTab tab, Point? at)
    {
        if (OpenWindow is null) return;
        var page = new MainPage { Main = Owner, OpenWindow = OpenWindow, StartFileDrag = StartFileDrag, PickSavePath = PickSavePath };
        Take(tab);
        page._tabs.Value = [tab];
        page._active.Value = tab;
        Owner._windows.Value = [.. Owner._windows.Value, page];
        OpenWindow(page, at);
        CloseIfEmpty();
    }

    /// <summary>独立窗口打开后，接管已经放在里面的标签。</summary>
    void MountDetached()
    {
        foreach (var tab in _tabs.Value) Own(tab);
        if (_active.Value is { } active)
        {
            active.IsActive = true;
            Root!.Host!.Dispatcher?.Post(active.FocusRemote); // 画面出现时它还不是当前标签，没有拿到焦点
        }
        ShowTitle();
    }

    void Own(SessionTab tab)
    {
        tab.Host = Root!.Host!;
        tab.Ended -= Close;
        tab.Ended += Close;
    }

    void ShowTitle()
    {
        if (Main is not null && HostWindow is { } window && _active.Value is { } tab) window.Title = tab.Profile.DisplayName;
    }

    /// <summary>从这个窗口拿走标签，连接保持不变。</summary>
    void Take(SessionTab tab)
    {
        int index = _tabs.Value.IndexOf(tab);
        if (index < 0) return;
        List<SessionTab> rest = [.. _tabs.Value.Where(t => t != tab)], beside = [.. LayoutOf(tab).Items.Where(t => t != tab)];
        if (ReferenceEquals(_active.Value, tab)) Activate(beside.Count > 0 ? beside[0] : rest.Count > 0 ? rest[Math.Min(index, rest.Count - 1)] : null);
        SetLayouts(LayoutOf(tab), LayoutOf(tab).Remove(tab));
        _tabs.Value = rest;
        tab.Ended -= Close;
    }

    void CloseIfEmpty()
    {
        if (Main is not null && _tabs.Value.Count == 0) HostWindow?.Close();
    }

    /// <summary>收下别的窗口的标签。</summary>
    void Adopt(SessionTab tab, MainPage from, int index)
    {
        from.Take(tab);
        Own(tab);
        List<SessionTab> next = [.. _tabs.Value];
        next.Insert(Math.Clamp(index, 0, next.Count), tab);
        _tabs.Value = next;
        Activate(tab);
        HostWindow?.Activate();
        from.CloseIfEmpty();
    }

    /// <summary>把独立窗口里的标签都放回主窗口。</summary>
    void ReturnToMain()
    {
        if (Main is not { } main) return;
        var active = _active.Value;
        foreach (var tab in _tabs.Value) main.Adopt(tab, this, int.MaxValue);
        if (active is not null) main.Activate(active);
    }

    // ---------------------------------------------------------------- 分屏

    const int MinPaneWidth = 240, MinPaneHeight = 160;

    /// <summary>有两个以上标签的布局；不在里面的标签单独显示。</summary>
    readonly State<List<PaneLayout<SessionTab>>> _layouts = new([]);
    readonly State<PaneBox?> _splitPreview = new(null);
    readonly Ref<Element> _paneArea = new();

    PaneLayout<SessionTab> LayoutOf(SessionTab tab) => _layouts.Value.Find(l => l.Items.Contains(tab)) ?? PaneLayout<SessionTab>.Of(tab);

    void SetLayouts(PaneLayout<SessionTab> old, PaneLayout<SessionTab>? changed)
    {
        List<PaneLayout<SessionTab>> next = [.. _layouts.Value.Where(l => l != old)];
        if (changed is not null && changed.Items.Count > 1) next.Add(changed);
        _layouts.Value = next;
    }

    /// <summary>和 <paramref name="beside"/> 并排显示。</summary>
    internal void Split(SessionTab tab, SessionTab beside, PaneSide side)
    {
        if (tab == beside) return;
        SetLayouts(LayoutOf(tab), LayoutOf(tab).Remove(tab));
        SetLayouts(LayoutOf(beside), LayoutOf(beside).Insert(tab, beside, side));
        Activate(tab);
    }

    internal void Unsplit(SessionTab tab)
    {
        SetLayouts(LayoutOf(tab), LayoutOf(tab).Remove(tab));
        Activate(tab);
    }

    /// <summary>点标签：已经显示着时把键盘焦点给它。</summary>
    void SwitchTo(SessionTab tab)
    {
        if (tab == _active.Value) tab.FocusRemote();
        else Activate(tab);
    }

    static string Percent(double value) => (value * 100).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "%";

    static string BoxStyle(PaneBox box) => $"left:{Percent(box.X)}; top:{Percent(box.Y)}; width:{Percent(box.Width)}; height:{Percent(box.Height)}";

    static string DividerStyle(PaneDivider d) => d.IsVertical
        ? $"left:{Percent(d.Area.X + d.Area.Width * d.Ratio)}; top:{Percent(d.Area.Y)}; height:{Percent(d.Area.Height)}"
        : $"top:{Percent(d.Area.Y + d.Area.Height * d.Ratio)}; left:{Percent(d.Area.X)}; width:{Percent(d.Area.Width)}";

    PaneDivider? _divider;

    void GrabDivider(PointerEvent e, PaneDivider divider)
    {
        if (e.Button != PointerButtons.Left || _paneArea.Current is not { } area) return;
        _divider = divider;
        area.SetPointerCapture(e.PointerId);
        e.StopPropagation();
    }

    void MoveDivider(PointerEvent e)
    {
        if (_divider is not { } divider || _active.Value is not { } active || _paneArea.Current is not { } area) return;
        if ((e.Buttons & PointerButtons.Left) == 0) { DropDivider(e); return; }
        var box = area.GetBoundingClientRect();
        double ratio = divider.IsVertical
            ? ((e.Position.X - box.X) / box.Width - divider.Area.X) / divider.Area.Width
            : ((e.Position.Y - box.Y) / box.Height - divider.Area.Y) / divider.Area.Height;
        SetLayouts(LayoutOf(active), LayoutOf(active).Resize(divider.Id, ratio));
        e.StopPropagation();
    }

    void DropDivider(PointerEvent e)
    {
        if (_divider is null) return;
        _divider = null;
        if (_paneArea.Current is { } area && area.HasPointerCapture(e.PointerId)) area.ReleasePointerCapture(e.PointerId);
        _active.Value?.FocusRemote();
    }

    // ---------------------------------------------------------------- 标签拖到哪里

    /// <param name="Page">放进这个窗口；null 表示打开新窗口。</param>
    /// <param name="Beside">和它并排；null 表示放进标签栏的 <paramref name="Index"/>。</param>
    sealed record TabTarget(MainPage? Page, int Index, SessionTab? Beside, PaneSide Side, PaneBox Preview);

    readonly State<bool> _stripTarget = new(false); // 别的窗口的标签会放进来
    readonly State<string> _tabHint = new("");
    TabTarget? _tabTarget;

    /// <summary>指针在屏幕上的位置。各个窗口的边框一样大，相减时抵消，所以不用管标题栏有多高。</summary>
    Point? OnScreen(Point at) => HostWindow?.Position is { } origin ? new(at.X + origin.X, at.Y + origin.Y) : null;

    bool Contains(Point at) => Root?.RootElement.GetBoundingClientRect().Contains(at) == true;

    TabTarget? FindTarget(SessionTab tab, Point at)
    {
        if (Contains(at)) return TargetAt(tab, at, own: true);
        if (OpenWindow is null) return null;
        if (OnScreen(at) is { } screen)
            foreach (var page in Pages)
                if (page != this && page.HostWindow is { WindowState: not WindowState.Minimized } window
                    && new Point(screen.X - window.Position.X, screen.Y - window.Position.Y) is var there && page.Contains(there))
                    return page.TargetAt(tab, there, own: false);
        return new(null, 0, null, default, default);
    }

    TabTarget? TargetAt(SessionTab tab, Point at, bool own)
    {
        var whole = own ? null : new TabTarget(this, _tabs.Value.Count, null, default, default);
        if (at.Y < ToolbarHeight || _active.Value is not { } active || _paneArea.Current is not { } area)
        {
            if (own) return null; // 自己的标签栏里是排序
            var items = _tabs.Value.Select(t => Search(Root!.RootElement, TabId(t))?.GetBoundingClientRect()).ToList();
            int index = items.FindIndex(b => b is { } box && at.X < box.X + box.Width / 2);
            return whole! with { Index = index < 0 ? items.Count : index };
        }
        var bounds = area.GetBoundingClientRect();
        double x = (at.X - bounds.X) / bounds.Width, y = (at.Y - bounds.Y) / bounds.Height;
        foreach (var (beside, box) in LayoutOf(active).Boxes)
        {
            if (x < box.X || x > box.X + box.Width || y < box.Y || y > box.Y + box.Height) continue;
            // 拖的就是正在看的标签：和挨着它的标签并排
            if ((beside == tab ? Neighbor(tab) : beside) is not { } partner || PaneLayout<SessionTab>.SideAt((x - box.X) / box.Width, (y - box.Y) / box.Height) is not { } side) return whole;
            var half = PaneLayout<SessionTab>.Half(box, side);
            if (half.Width * bounds.Width < MinPaneWidth || half.Height * bounds.Height < MinPaneHeight) return whole;
            return new(this, _tabs.Value.Count, partner, side, half);
        }
        return whole;
    }

    /// <summary>挨着它、同样没有分屏的标签。</summary>
    SessionTab? Neighbor(SessionTab tab)
    {
        if (LayoutOf(tab).Items.Count > 1) return null;
        int index = _tabs.Value.IndexOf(tab);
        return _tabs.Value.Where(t => t != tab && LayoutOf(t).Items.Count == 1).MinBy(t => Math.Abs(_tabs.Value.IndexOf(t) - index));
    }

    void ShowTarget(TabTarget? target)
    {
        _tabTarget = target;
        foreach (var page in Pages)
        {
            page._splitPreview.Value = target?.Page == page && target.Beside is not null ? target.Preview : null;
            page._stripTarget.Value = target?.Page == page && target.Beside is null;
        }
        _tabHint.Value = target is null ? "" : target.Page is null ? "松开后放到新窗口" : target.Beside is { } beside ? $"松开后和“{beside.Profile.DisplayName}”并排" : "松开后放到那个窗口";
    }

    void DropOnTarget(SessionTab tab, TabTarget target, Point at)
    {
        if (target.Page is null)
        {
            const int GrabX = 120, GrabY = 24; // 新窗口的标签大致落在指针下面
            Point? corner = OnScreen(at) is { } screen ? new(screen.X - GrabX, screen.Y - GrabY) : null;
            if (Main is not null && _tabs.Value.Count == 1) // 整个窗口只有它，挪窗口就行
            {
                if (corner is { } to && HostWindow is { } window) window.Position = to;
            }
            else Detach(tab, corner);
            return;
        }
        if (target.Page != this) target.Page.Adopt(tab, this, target.Index);
        if (target.Beside is { } beside) target.Page.Split(tab, beside, target.Side);
    }
}
