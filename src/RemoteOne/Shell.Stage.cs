using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Ui;

namespace RemoteOne;

/// <summary>分屏、独立窗口，以及会话小画面的拖动。</summary>
public sealed partial class Shell
{
    // ---------------------------------------------------------------- 窗口

    /// <summary>打开一个独立窗口；位置为 null 时由系统决定。为 null 时会话不能拖出窗口。</summary>
    public Action<Shell, Point?>? OpenWindow { get; set; }

    /// <summary>关掉主窗口会结束整个程序，还有连接时先问一下。</summary>
    void AskBeforeClosing(WindowClosingEventArgs e)
    {
        int count = Workspace.Live.Count(s => s.Phase == LivePhase.Live), others = Workspace.Windows.Value.Count - 1;
        if (e.IsProgrammatic || count == 0 || Workspace.Preferences.ClosesWithoutAsking && others == 0) return;
        e.Cancel = true;
        Ask(shell => new ClosingCard { Shell = shell, Text = $"{count} 个会话会断开" + (others > 0 ? $"，另外 {others} 个窗口也会关掉。" : "。"), Confirmed = CloseEverything });
    }

    void CloseEverything()
    {
        foreach (var shell in Workspace.Windows.Value.Where(s => s != this)) shell.HostWindow?.Close();
        HostWindow?.Close();
    }

    /// <summary>放到一个新的窗口里。</summary>
    /// <param name="at">窗口左上角在屏幕上的位置。</param>
    internal void Detach(LiveSession session, Point? at)
    {
        if (OpenWindow is null) return;
        var shell = new Shell(Workspace) { IsMain = false, OpenWindow = OpenWindow, StartFileDrag = StartFileDrag, PickSavePath = PickSavePath };
        Take(session);
        shell._live.Value = [session];
        shell._active.Value = session;
        Workspace.Windows.Value = [.. Workspace.Windows.Value, shell];
        OpenWindow(shell, at);
        CloseIfEmpty();
    }

    /// <summary>独立窗口打开后，接管已经放在里面的会话。</summary>
    void TakeOver()
    {
        foreach (var session in _live.Value) Own(session);
        if (_active.Value is { } active)
        {
            active.IsActive = true;
            Root!.Host!.Dispatcher?.Post(active.FocusRemote); // 画面出现时它还不是当前的会话，没有拿到焦点
        }
        ShowTitle();
    }

    void ShowTitle()
    {
        if (!IsMain && HostWindow is { } window && _active.Value is { } session) window.Title = session.Title;
    }

    /// <summary>从这个窗口拿走会话，连接保持不变。正看着它时换到旁边的一个，都没有了就回到设备墙。</summary>
    void Take(LiveSession session)
    {
        int index = _live.Value.IndexOf(session);
        if (index < 0) return;
        List<LiveSession> rest = [.. _live.Value.Where(s => s != session)], beside = [.. LayoutOf(session).Items.Where(s => s != session)];
        SetLayouts(LayoutOf(session), LayoutOf(session).Remove(session));
        if (_active.Value == session)
        {
            bool shown = Shown == session;
            session.IsActive = false;
            _active.Value = null;
            var next = beside.Count > 0 ? beside[0] : rest.Count > 0 ? rest[Math.Min(index, rest.Count - 1)] : null;
            if (next is not null && shown) Activate(next);
            else _active.Value = next;
        }
        _live.Value = rest;
        session.Ended -= Close;
    }

    void CloseIfEmpty()
    {
        if (!IsMain && _live.Value.Count == 0) HostWindow?.Close();
    }

    /// <summary>收下别的窗口的会话。</summary>
    void Adopt(LiveSession session, Shell from, int index)
    {
        from.Take(session);
        Own(session);
        List<LiveSession> next = [.. _live.Value];
        next.Insert(Math.Clamp(index, 0, next.Count), session);
        _live.Value = next;
        Activate(session);
        HostWindow?.Activate();
        from.CloseIfEmpty();
    }

    /// <summary>把独立窗口里的会话都放回主窗口。</summary>
    internal void ReturnToMain()
    {
        var main = Workspace.Main;
        var active = _active.Value;
        foreach (var session in _live.Value.ToList()) main.Adopt(session, this, int.MaxValue);
        if (active is not null) main.Activate(active);
    }

    // ---------------------------------------------------------------- 分屏

    const int MinPaneWidth = 240, MinPaneHeight = 160;

    /// <summary>有两个以上会话的布局；不在里面的单独显示。</summary>
    readonly State<List<PaneLayout<LiveSession>>> _layouts = new([]);
    readonly State<PaneBox?> _splitPreview = new(null);
    readonly Ref<Element> _paneArea = new();

    PaneLayout<LiveSession> LayoutOf(LiveSession session) => _layouts.Value.Find(l => l.Items.Contains(session)) ?? PaneLayout<LiveSession>.Of(session);

    void SetLayouts(PaneLayout<LiveSession> old, PaneLayout<LiveSession>? changed)
    {
        List<PaneLayout<LiveSession>> next = [.. _layouts.Value.Where(l => l != old)];
        if (changed is not null && changed.Items.Count > 1) next.Add(changed);
        _layouts.Value = next;
    }

    /// <summary>和 <paramref name="beside"/> 并排显示。</summary>
    internal void Split(LiveSession session, LiveSession beside, PaneSide side)
    {
        if (session == beside) return;
        SetLayouts(LayoutOf(session), LayoutOf(session).Remove(session));
        SetLayouts(LayoutOf(beside), LayoutOf(beside).Insert(session, beside, side));
        Activate(session);
    }

    internal bool IsSplit(LiveSession session) => LayoutOf(session).Items.Count > 1;

    /// <summary>在画面右边打开同一台设备的文件，可以直接拖来拖去。</summary>
    internal void OpenFilesBeside(LiveSession session)
    {
        var files = _live.Value.Find(s => s.Device.Id == session.Device.Id && s.Way == Way.Files);
        if (files is null) _live.Value = [.. _live.Value, files = NewSession(session.Device, Way.Files)];
        if (!LayoutOf(session).Items.Contains(files)) Split(files, session, PaneSide.Right);
        else Activate(files);
        if (files.Phase == LivePhase.Ended) files.Connect();
    }

    internal void Unsplit(LiveSession session)
    {
        SetLayouts(LayoutOf(session), LayoutOf(session).Remove(session));
        Activate(session);
    }

    // ---------------------------------------------------------------- 现场

    /// <summary>把现在的分屏存成现场，以后一点全部打开。</summary>
    internal void SaveScene(LiveSession session)
    {
        var layout = LayoutOf(session).Fold(s => new SceneNode { DeviceId = s.Device.Id, Way = s.Way },
            (isVertical, ratio, first, second) => new SceneNode { IsVertical = isVertical, Ratio = ratio, First = first, Second = second });
        string name = string.Join(" + ", layout.Leaves.Select(l => Workspace.Library.Find(l.DeviceId)?.DisplayName).Distinct());
        if (Workspace.Save(Workspace.Library.Put(new Scene { Name = name, Layout = layout }))) Workspace.Tell("已存为现场", "在主页最上面，点一下就全部打开");
    }

    /// <summary>打开现场里的每一台，并照原样摆好。已经开着的直接用。</summary>
    internal void Open(Scene scene)
    {
        List<LiveSession> used = [];
        if (Place(scene.Layout) is not { } layout) return;
        foreach (var session in used) SetLayouts(LayoutOf(session), LayoutOf(session).Remove(session));
        _layouts.Value = layout.Items.Count > 1 ? [.. _layouts.Value, layout] : _layouts.Value;
        foreach (var session in used)
            if (session.Phase == LivePhase.Ended) session.Connect();
        Activate(used[0]);

        PaneLayout<LiveSession>? Place(SceneNode node)
        {
            if (node is { First: { } one, Second: { } two })
                return (Place(one), Place(two)) switch { (null, var rest) => rest, (var rest, null) => rest, var (first, second) => PaneLayout<LiveSession>.Join(node.IsVertical, node.Ratio, first, second) };
            if (Workspace.Library.Find(node.DeviceId) is not { } device || !device.Ways.Contains(node.Way)) return null; // 后来删掉的跳过
            var session = _live.Value.Find(s => s.Device.Id == device.Id && s.Way == node.Way && !used.Contains(s));
            if (session is null) _live.Value = [.. _live.Value, session = NewSession(device, node.Way)];
            used.Add(session);
            return PaneLayout<LiveSession>.Of(session);
        }
    }

    bool _clickedPane;

    /// <summary>点分屏里的另一格就切换过去；画面和命令行自己会处理点击，所以要先看到。</summary>
    void ClickPane(PointerEvent e)
    {
        if (Shown is not { } active) return;
        LiveSession? session = null;
        for (var element = e.Target as Element; element is not null && session is null; element = element.Parent)
            if (element.Id is { } id && id.StartsWith("pane-", StringComparison.Ordinal)) session = _live.Value.Find(t => $"pane-{t.Key}" == id);
        if (session is null || session == active) return;
        _clickedPane = true;
        Activate(session);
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

    // ---------------------------------------------------------------- 会话拖到哪里

    /// <param name="Page">放进这个窗口；null 表示打开新窗口。</param>
    /// <param name="Beside">和它并排；null 表示放进轨道的 <paramref name="Index"/>。</param>
    sealed record DropPlace(Shell? Page, int Index, LiveSession? Beside, PaneSide Side, PaneBox Preview);

    readonly State<bool> _railTarget = new(false); // 别的窗口的会话会放进来
    readonly State<string> _dragHint = new("");
    DropPlace? _place;

    /// <summary>指针在屏幕上的位置。各个窗口的边框一样大，相减时抵消，所以不用管标题栏有多高。</summary>
    Point? OnScreen(Point at) => HostWindow?.Position is { } origin ? new(at.X + origin.X, at.Y + origin.Y) : null;

    internal bool Contains(Point at) => Root?.RootElement.GetBoundingClientRect().Contains(at) == true;

    DropPlace? FindTarget(LiveSession session, Point at)
    {
        if (Contains(at)) return TargetAt(session, at, own: true);
        if (OpenWindow is null) return null;
        if (OnScreen(at) is { } screen)
            foreach (var page in Workspace.Windows.Value)
                if (page != this && page.HostWindow is { WindowState: not WindowState.Minimized } window
                    && new Point(screen.X - window.Position.X, screen.Y - window.Position.Y) is var there && page.Contains(there))
                    return page.TargetAt(session, there, own: false);
        return new(null, 0, null, default, default);
    }

    DropPlace? TargetAt(LiveSession session, Point at, bool own)
    {
        var whole = own ? null : new DropPlace(this, _live.Value.Count, null, default, default);
        if (at.X < RailWidth || Shown is not { } active || _paneArea.Current is not { } area)
        {
            if (own) return null; // 自己的轨道里是排序
            var items = _live.Value.Select(t => AskCard.Find(Root!.RootElement, ThumbId(t))?.GetBoundingClientRect()).ToList();
            int index = items.FindIndex(b => b is { } box && at.Y < box.Y + box.Height / 2);
            return whole! with { Index = index < 0 ? items.Count : index };
        }
        var bounds = area.GetBoundingClientRect();
        double x = (at.X - bounds.X) / bounds.Width, y = (at.Y - bounds.Y) / bounds.Height;
        foreach (var (beside, box) in LayoutOf(active).Boxes)
        {
            if (x < box.X || x > box.X + box.Width || y < box.Y || y > box.Y + box.Height) continue;
            // 拖的就是正在看的：和挨着它的一个并排
            if ((beside == session ? Neighbor(session) : beside) is not { } partner || PaneLayout<LiveSession>.SideAt((x - box.X) / box.Width, (y - box.Y) / box.Height) is not { } side) return whole;
            var half = PaneLayout<LiveSession>.Half(box, side);
            if (half.Width * bounds.Width < MinPaneWidth || half.Height * bounds.Height < MinPaneHeight) return whole;
            return new(this, _live.Value.Count, partner, side, half);
        }
        return whole;
    }

    /// <summary>挨着它、同样没有分屏的会话。</summary>
    LiveSession? Neighbor(LiveSession session)
    {
        if (LayoutOf(session).Items.Count > 1) return null;
        int index = _live.Value.IndexOf(session);
        return _live.Value.Where(t => t != session && LayoutOf(t).Items.Count == 1).MinBy(t => Math.Abs(_live.Value.IndexOf(t) - index));
    }

    void ShowTarget(DropPlace? target)
    {
        _place = target;
        foreach (var page in Workspace.Windows.Value)
        {
            page._splitPreview.Value = target?.Page == page && target.Beside is not null ? target.Preview : null;
            page._railTarget.Value = target?.Page == page && target.Beside is null;
        }
        _dragHint.Value = target is null ? "" : target.Page is null ? "松开后放到新窗口" : target.Beside is { } beside ? $"松开后和“{beside.Title}”并排" : "松开后放到那个窗口";
    }

    void DropOnTarget(LiveSession session, DropPlace target, Point at)
    {
        if (target.Page is null)
        {
            const int GrabX = 44, GrabY = 80; // 新窗口里的小画面大致落在指针下面
            Point? corner = OnScreen(at) is { } screen ? new(screen.X - GrabX, screen.Y - GrabY) : null;
            if (!IsMain && _live.Value.Count == 1) // 整个窗口只有它，挪窗口就行
            {
                if (corner is { } to && HostWindow is { } window) window.Position = to;
            }
            else Detach(session, corner);
            return;
        }
        if (target.Page != this) target.Page.Adopt(session, this, target.Index);
        if (target.Beside is { } beside) target.Page.Split(session, beside, target.Side);
    }

    // ---------------------------------------------------------------- 轨道上的小画面

    readonly State<LiveSession?> _thumbDrop = new(null);
    readonly HoverTimer _hover;

    /// <summary>拖着文件在小画面上停一会儿就切过去；直接放下也行，放完切过去看进度。</summary>
    internal void DragOverThumb(DragEvent e, LiveSession session)
    {
        bool holding = Dragged.HasFiles(e.Data) || Dragged.Text(e.Data) is not null, accepts = session.AcceptsOnThumb(e);
        _hover.Over(holding ? session : null, () => Activate(session));
        e.Effect = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        _thumbDrop.Value = accepts ? session : null;
    }

    internal void LeaveThumb()
    {
        _hover.Cancel();
        _thumbDrop.Value = null;
    }

    internal void DropOnThumb(DragEvent e, LiveSession session)
    {
        DragOverThumb(e, session);
        LeaveThumb();
        if (e.Effect == DragDropEffects.None) return;
        session.DropOnThumb(e);
        Activate(session);
    }

    // ---------------------------------------------------------------- 会话：排序、分屏、拖出窗口

    /// <summary>移动这么远才算拖动，点击时手抖不算。</summary>
    internal const float DragThreshold = 6;

    /// <summary>离开轨道这么远才算拖走，上下排序时稍微偏一点没关系。</summary>
    const float LeaveRail = 14;

    readonly State<LiveSession?> _dragging = new(null);
    LiveSession? _grabbed;
    Point _grabbedAt;
    List<LiveSession> _orderBefore = [];
    Element? _captured;
    long _capturedPointer;
    bool _ignoreClick;

    internal static string ThumbId(LiveSession session) => $"live-{session.Key}";

    internal bool IsDropTarget(LiveSession session) => _thumbDrop.Value == session;
    internal bool IsDragging(LiveSession session) => _dragging.Value == session;
    internal bool IsRailTarget => _railTarget.Value;

    /// <summary>正在屏幕上，包括分屏里的其他几格。</summary>
    internal bool IsVisible(LiveSession session) => Shown is { } shown && LayoutOf(shown).Items.Contains(session);

    internal void GrabThumb(PointerEvent e, LiveSession session)
    {
        _ignoreClick = false;
        if (e.Button == PointerButtons.Left) (_grabbed, _grabbedAt) = (session, e.Position);
        else if (e.Button == PointerButtons.Middle) Close(session);
    }

    internal static bool IsBeyondThreshold(Point from, Point to) => Math.Abs(to.X - from.X) + Math.Abs(to.Y - from.Y) >= DragThreshold;

    internal void Capture(Element element, PointerEvent e)
    {
        element.SetPointerCapture(e.PointerId); // 拖出去也继续跟着
        (_captured, _capturedPointer) = (element, e.PointerId);
    }

    internal void ReleaseCapture()
    {
        if (_captured?.HasPointerCapture(_capturedPointer) == true) _captured.ReleasePointerCapture(_capturedPointer);
        _captured = null;
    }

    /// <summary>移动得快时，指针一下子就到了轨道外面，所以离开轨道时也要处理。</summary>
    internal void MoveThumb(PointerEvent e)
    {
        if (_grabbed is not { } session || e.CurrentTarget is not Element rail) return;
        if ((e.Buttons & PointerButtons.Left) == 0) { CancelThumb(); return; }
        if (_dragging.Value is null)
        {
            if (!IsBeyondThreshold(_grabbedAt, e.Position)) return;
            Capture(rail, e);
            _dragging.Value = session;
            _orderBefore = _live.Value;
        }
        e.StopPropagation();
        float y = (float)e.Position.Y;
        var tabs = _live.Value;
        int index = tabs.IndexOf(session);
        if (index < 0) { CancelThumb(); return; } // 拖动途中断开关掉了
        bool inRail = Contains(e.Position) && e.Position.X < RailWidth + LeaveRail;
        ShowTarget(inRail ? null : FindTarget(session, e.Position));
        if (!inRail) // 拖出去是要放到别处，路过时换的位置不算
        {
            RestoreOrder();
            return;
        }
        Element[] items = [.. rail.Children];
        if (!items.Select(i => i.Id).SequenceEqual(tabs.Select(ThumbId))) return; // 刚换过位置，还没重新排版
        var own = items[index].GetBoundingClientRect();
        // 除了越过邻居的中点，还要保证换过去之后指针落在自己身上，否则高矮不一的两个会来回跳
        if (index > 0 && items[index - 1].GetBoundingClientRect() is var above && y < Math.Min(above.Y + above.Height / 2, above.Y + own.Height)) Swap(index, index - 1);
        else if (index < tabs.Count - 1 && items[index + 1].GetBoundingClientRect() is var below
            && y > Math.Max(below.Y + below.Height / 2, below.Y + below.Height - own.Height)) Swap(index, index + 1);

        void Swap(int from, int to)
        {
            List<LiveSession> next = [.. tabs];
            (next[from], next[to]) = (next[to], next[from]);
            _live.Value = next;
        }
    }

    internal void DropThumb(PointerEvent e)
    {
        var (session, target) = (_dragging.Value, _place);
        EndThumb();
        if (session is not null && target is not null && _live.Value.Contains(session)) DropOnTarget(session, target, e.Position);
    }

    /// <summary>放弃拖动，顺序恢复原样。</summary>
    /// <param name="held">按钮还按着，松开时才算完。</param>
    internal void CancelThumb(bool held = false)
    {
        RestoreOrder();
        EndThumb(held);
    }

    void RestoreOrder()
    {
        if (_dragging.Value is not null && _live.Value != _orderBefore && _orderBefore.Count == _live.Value.Count && _orderBefore.TrueForAll(_live.Value.Contains)) _live.Value = _orderBefore;
    }

    void EndThumb(bool held = false)
    {
        if (_dragging.Value is not null)
        {
            IgnoreClick(held);
            ReleaseCapture();
            ShowTarget(null);
        }
        (_grabbed, _dragging.Value) = (null, null);
    }

    /// <summary>拖动途中按 Esc 放弃，返回是否有东西可以放弃。拖文件由系统处理，这里管会话和设备卡片。</summary>
    bool CancelDrag(KeyEvent e)
    {
        if (e.Key != "Escape" || (_dragging.Value is null && CancelCards is null)) return false;
        CancelThumb(held: true);
        CancelCards?.Invoke();
        return true;
    }

    /// <summary>设备墙里正在拖卡片时，用来放弃拖动。</summary>
    internal Action? CancelCards { get; set; }

    /// <summary>拖完松手不算点击，否则会切换会话、连接设备，甚至点到关闭按钮。</summary>
    internal void IgnoreClick(bool held)
    {
        _ignoreClick = true;
        if (!held) ForgetClickLater();
    }

    /// <summary>松手不一定带来点击，不能留给下一次。</summary>
    void ForgetClickLater()
    {
        Root?.Host?.Dispatcher?.Post(() => _ignoreClick = false);
    }

    /// <summary>又按下了，之前的拖动不再影响点击。</summary>
    internal void ForgetClick() => _ignoreClick = false;

    internal bool WasDragged() => _ignoreClick;
}
