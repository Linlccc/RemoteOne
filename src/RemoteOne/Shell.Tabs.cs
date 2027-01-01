using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace RemoteOne;

/// <summary>标签栏的拖动：文件拖到标签上，标签的排序、分屏和拖出窗口。</summary>
public sealed partial class Shell
{
    readonly State<SessionTab?> _tabDrop = new(null);
    readonly HoverTimer _hover;

    /// <summary>拖着文件在标签上停一会儿就切过去；直接放下也行，放完切过去看进度。</summary>
    void DragOverTab(DragEvent e, SessionTab tab)
    {
        bool holding = Dragged.HasFiles(e.Data) || Dragged.Text(e.Data) is not null, accepts = tab.AcceptsOnTab(e);
        _hover.Over(holding ? tab : null, () => Activate(tab));
        e.Effect = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        _tabDrop.Value = accepts ? tab : null;
    }

    void LeaveTab()
    {
        _hover.Cancel();
        _tabDrop.Value = null;
    }

    void DropOnTab(DragEvent e, SessionTab tab)
    {
        DragOverTab(e, tab);
        LeaveTab();
        if (e.Effect == DragDropEffects.None) return;
        tab.DropOnTab(e);
        Activate(tab);
    }

    // ---------------------------------------------------------------- 标签：排序、分屏、拖出窗口

    /// <summary>移动这么远才算拖动，点击时手抖不算。</summary>
    internal const float DragThreshold = 6;

    /// <summary>离开标签栏这么远才算拖走，左右排序时稍微偏一点没关系。</summary>
    const float LeaveStrip = 14;

    readonly State<SessionTab?> _draggingTab = new(null);
    SessionTab? _grabbedTab;
    Point _grabbedTabAt;
    List<SessionTab> _tabsBefore = [];
    Element? _captured;
    long _capturedPointer;
    bool _ignoreClick;

    static string TabId(SessionTab tab) => $"tab-item-{tab.Key}";

    string TabClass(SessionTab tab) => "tab"
        + (tab == _active.Value ? " selected" : _active.Value is { } active && LayoutOf(active).Items.Contains(tab) ? " shown" : "")
        + (tab == _draggingTab.Value ? " dragging" : "") + (tab == _tabDrop.Value ? " drop" : "");

    /// <summary>连着的不用标，只标出正在连接和断开的。</summary>
    internal static string DotOf(SessionTab tab) =>
        tab.Session is null && tab.Retry.Length == 0 ? "dot off" : tab.Status.Length > 0 ? "dot busy" : "";

    void GrabTab(PointerEvent e, SessionTab tab)
    {
        _ignoreClick = false;
        if (e.Button == PointerButtons.Left) (_grabbedTab, _grabbedTabAt) = (tab, e.Position);
        else if (e.Button == PointerButtons.Middle) Close(tab);
        _menuTab.Value = tab;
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

    /// <summary>移动得快时，指针一下子就到了标签栏外面，所以离开标签栏时也要处理。</summary>
    void MoveTab(PointerEvent e)
    {
        if (_grabbedTab is not { } tab || e.CurrentTarget is not Element strip) return;
        if ((e.Buttons & PointerButtons.Left) == 0) { CancelTab(); return; }
        if (_draggingTab.Value is null)
        {
            if (!IsBeyondThreshold(_grabbedTabAt, e.Position)) return;
            Capture(strip, e);
            _draggingTab.Value = tab;
            _tabsBefore = _tabs.Value;
        }
        e.StopPropagation();
        float x = (float)e.Position.X;
        var tabs = _tabs.Value;
        int index = tabs.IndexOf(tab);
        if (index < 0) { CancelTab(); return; } // 拖动途中断开关掉了
        bool inStrip = Contains(e.Position) && e.Position.Y < StripHeight + LeaveStrip;
        ShowTarget(inStrip ? null : FindTarget(tab, e.Position));
        if (!inStrip) return;
        Element[] items = [.. strip.Children];
        if (!items.Select(i => i.Id).SequenceEqual(tabs.Select(TabId))) return; // 刚换过位置，还没重新排版
        var own = items[index].GetBoundingClientRect();
        // 除了越过邻居的中点，还要保证换过去之后指针落在自己身上，否则宽窄不一的两个标签会来回跳
        if (index > 0 && items[index - 1].GetBoundingClientRect() is var left && x < Math.Min(left.X + left.Width / 2, left.X + own.Width)) Swap(index, index - 1);
        else if (index < tabs.Count - 1 && items[index + 1].GetBoundingClientRect() is var right
            && x > Math.Max(right.X + right.Width / 2, right.X + right.Width - own.Width)) Swap(index, index + 1);

        void Swap(int from, int to)
        {
            List<SessionTab> next = [.. tabs];
            (next[from], next[to]) = (next[to], next[from]);
            _tabs.Value = next;
        }
    }

    void DropTab(PointerEvent e)
    {
        var (tab, target) = (_draggingTab.Value, _tabTarget);
        EndTab();
        if (tab is not null && target is not null && _tabs.Value.Contains(tab)) DropOnTarget(tab, target, e.Position);
    }

    /// <summary>放弃拖动，顺序恢复原样。</summary>
    /// <param name="held">按钮还按着，松开时才算完。</param>
    void CancelTab(bool held = false)
    {
        if (_draggingTab.Value is not null && _tabsBefore.Count == _tabs.Value.Count && _tabsBefore.TrueForAll(_tabs.Value.Contains)) _tabs.Value = _tabsBefore;
        EndTab(held);
    }

    void EndTab(bool held = false)
    {
        if (_draggingTab.Value is not null)
        {
            IgnoreClick(held);
            ReleaseCapture();
            ShowTarget(null);
        }
        (_grabbedTab, _draggingTab.Value) = (null, null);
    }

    /// <summary>拖动途中按 Esc 放弃，返回是否有东西可以放弃。拖文件由系统处理，这里管标签和列表里的电脑。</summary>
    bool CancelDrag(KeyEvent e)
    {
        if (e.Key != "Escape" || (_draggingTab.Value is null && CancelCards is null)) return false;
        CancelTab(held: true);
        CancelCards?.Invoke();
        return true;
    }

    /// <summary>主页里正在拖电脑时，用来放弃拖动。</summary>
    internal Action? CancelCards { get; set; }

    /// <summary>拖完松手不算点击，否则会切换标签、连接电脑，甚至点到关闭按钮。</summary>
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
