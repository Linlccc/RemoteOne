using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>分屏和独立窗口。</summary>
public sealed partial class Shell
{
    // ---------------------------------------------------------------- 窗口

    /// <summary>打开一个独立窗口显示给出的页面；位置为 null 时由系统决定。为 null 时标签不能拖出窗口。</summary>
    public Action<Shell, Point?>? OpenWindow { get; set; }

    /// <summary>关掉主窗口会结束整个程序，还有连接时先问一下。</summary>
    void AskBeforeClosing(WindowClosingEventArgs e)
    {
        int count = Workspace.Tabs.Count(t => t.Session is not null), others = Workspace.Windows.Value.Count - 1;
        if (e.IsProgrammatic || count == 0 || Workspace.Settings.ClosesWithoutAsking && others == 0) return;
        e.Cancel = true;
        Show(new ConfirmRequest("关闭 RemoteOne？", $"{count} 个连接会断开" + (others > 0 ? $"，另外 {others} 个窗口也会关掉。" : "。"), "全部关闭", CloseEverything));
    }

    void CloseEverything()
    {
        foreach (var shell in Workspace.Windows.Value.Where(s => s != this)) shell.HostWindow?.Close();
        HostWindow?.Close();
    }

    /// <summary>放到一个新的窗口里。</summary>
    /// <param name="at">窗口左上角在屏幕上的位置。</param>
    internal void Detach(SessionTab tab, Point? at)
    {
        if (OpenWindow is null) return;
        var shell = new Shell(Workspace) { IsMain = false, OpenWindow = OpenWindow, StartFileDrag = StartFileDrag, PickSavePath = PickSavePath };
        Take(tab);
        shell._tabs.Value = [tab];
        shell._active.Value = tab;
        Workspace.Windows.Value = [.. Workspace.Windows.Value, shell];
        OpenWindow(shell, at);
        CloseIfEmpty();
    }

    /// <summary>独立窗口打开后，接管已经放在里面的标签。</summary>
    void TakeOver()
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
        if (!IsMain && HostWindow is { } window && _active.Value is { } tab) window.Title = tab.Profile.DisplayName;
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
        if (!IsMain && _tabs.Value.Count == 0) HostWindow?.Close();
    }

    /// <summary>收下别的窗口的标签。</summary>
    void Adopt(SessionTab tab, Shell from, int index)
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
        var main = Workspace.Main;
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

    bool _clickedPane;

    /// <summary>点分屏里的另一格就切换过去；画面和命令行自己会处理点击，所以要先看到。</summary>
    void ClickPane(PointerEvent e)
    {
        if (_active.Value is not { } active) return;
        SessionTab? tab = null;
        for (var element = e.Target as Element; element is not null && tab is null; element = element.Parent)
            if (element.Id is { } id && id.StartsWith("pane-tab-item-", StringComparison.Ordinal)) tab = _tabs.Value.Find(t => "pane-" + TabId(t) == id);
        if (tab is null || tab == active) return;
        _clickedPane = true;
        Activate(tab);
        Root?.Host?.Dispatcher?.Post(() => _clickedPane = false);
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
    sealed record TabTarget(Shell? Page, int Index, SessionTab? Beside, PaneSide Side, PaneBox Preview);

    readonly State<bool> _stripTarget = new(false); // 别的窗口的标签会放进来
    readonly State<string> _tabHint = new("");
    TabTarget? _tabTarget;

    /// <summary>指针在屏幕上的位置。各个窗口的边框一样大，相减时抵消，所以不用管标题栏有多高。</summary>
    Point? OnScreen(Point at) => HostWindow?.Position is { } origin ? new(at.X + origin.X, at.Y + origin.Y) : null;

    internal bool Contains(Point at) => Root?.RootElement.GetBoundingClientRect().Contains(at) == true;

    TabTarget? FindTarget(SessionTab tab, Point at)
    {
        if (Contains(at)) return TargetAt(tab, at, own: true);
        if (OpenWindow is null) return null;
        if (OnScreen(at) is { } screen)
            foreach (var page in Workspace.Windows.Value)
                if (page != this && page.HostWindow is { WindowState: not WindowState.Minimized } window
                    && new Point(screen.X - window.Position.X, screen.Y - window.Position.Y) is var there && page.Contains(there))
                    return page.TargetAt(tab, there, own: false);
        return new(null, 0, null, default, default);
    }

    TabTarget? TargetAt(SessionTab tab, Point at, bool own)
    {
        var whole = own ? null : new TabTarget(this, _tabs.Value.Count, null, default, default);
        if (at.Y < StripHeight || _active.Value is not { } active || _paneArea.Current is not { } area)
        {
            if (own) return null; // 自己的标签栏里是排序
            var items = _tabs.Value.Select(t => Ui.Modal.Find(Root!.RootElement, TabId(t))?.GetBoundingClientRect()).ToList();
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
        foreach (var page in Workspace.Windows.Value)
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
            if (!IsMain && _tabs.Value.Count == 1) // 整个窗口只有它，挪窗口就行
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
