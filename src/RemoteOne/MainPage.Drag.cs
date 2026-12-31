using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>主页的拖动：文件拖到标签、拖到列表导入、拖到密钥输入框，标签的排序和拖走，以及卡片的整理。</summary>
public sealed partial class MainPage
{
    // ---------------------------------------------------------------- 拖入文件

    readonly State<bool> _importTarget = new(false);
    readonly State<SessionTab?> _tabDrop = new(null);
    readonly HoverTimer _hover;
    readonly EdgeScroller _scroller;

    public MainPage()
    {
        _hover = new(() => Root?.Host?.Dispatcher);
        _scroller = new(() => Root?.Host?.Dispatcher);
    }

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

    /// <summary>侧边面板或对话框开着时不接收，免得填到一半的内容被导入的结果打断。</summary>
    bool CanImport(DragEvent e) => _panel.Value == Panel.None && !_credentialOpen.Value && e.Data.Files.Count > 0;

    void DragImport(DragEvent e)
    {
        bool accepts = CanImport(e);
        e.Effect = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        _importTarget.Value = accepts;
    }

    async void DropImport(DragEvent e)
    {
        _importTarget.Value = false;
        if (!CanImport(e)) return;
        try
        {
            if (e.Data.Files.FirstOrDefault(f => Path.GetExtension(f.Name).ToLowerInvariant() is not (".rdp" or ".json")) is { } other)
                throw new RemoteSessionException($"“{other.Name}”不是连接文件，只能导入 .rdp 和 .json");
            await Import(e.Data.Files);
        }
        catch (Exception error) { (_error.Value, _message.Value) = ("导入失败：" + error.Message, ""); }
    }

    readonly State<State<string>?> _keyTarget = new(null);

    string KeyRowClass(State<string> key) => _keyTarget.Value == key ? "row key-target" : "row";

    /// <summary>密钥文件拖到输入框上，只记下位置，和点“选择”一样。</summary>
    void DragKey(DragEvent e, State<string> key)
    {
        bool accepts = FileBrowser.LocalPaths(e.Data) is [var path] && !Directory.Exists(path);
        e.Effect = accepts ? DragDropEffects.Link : DragDropEffects.None;
        if (accepts && (e.AllowedEffects & DragDropEffects.Link) == 0) e.Effect = DragDropEffects.Copy;
        _keyTarget.Value = accepts ? key : null;
        e.StopPropagation();
    }

    void DropKey(DragEvent e, State<string> key)
    {
        _keyTarget.Value = null;
        e.StopPropagation();
        if (FileBrowser.LocalPaths(e.Data) is [var path] && !Directory.Exists(path)) key.Value = path;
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

    void GrabTab(PointerEvent e, SessionTab tab)
    {
        _ignoreClick = false;
        if (e.Button == PointerButtons.Left) (_grabbedTab, _grabbedTabAt) = (tab, e.Position);
    }

    static bool IsBeyondThreshold(Point from, Point to) => Math.Abs(to.X - from.X) + Math.Abs(to.Y - from.Y) >= DragThreshold;

    void Capture(Element element, PointerEvent e)
    {
        element.SetPointerCapture(e.PointerId); // 拖出去也继续跟着
        (_captured, _capturedPointer) = (element, e.PointerId);
    }

    void ReleaseCapture()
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
        bool inStrip = Contains(e.Position) && e.Position.Y < ToolbarHeight + LeaveStrip;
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

    /// <summary>拖动途中按 Esc 放弃。拖文件由系统处理，这里管标签和卡片。</summary>
    void CancelDragOnEscape(KeyEvent e)
    {
        if (e.Key != "Escape" || (_draggingTab.Value is null && _draggingCards.Value.Count == 0)) return;
        CancelTab(held: true);
        CancelCard(held: true);
        e.PreventDefault();
        e.StopPropagation();
    }

    /// <summary>拖完松手不算点击，否则会切换标签、连接电脑，甚至点到关闭按钮。</summary>
    void IgnoreClick(bool held)
    {
        _ignoreClick = true;
        if (!held) ForgetClickLater();
    }

    /// <summary>松手不一定带来点击，不能留给下一次。</summary>
    void ForgetClickLater()
    {
        Root?.Host?.Dispatcher?.Post(() => _ignoreClick = false);
    }

    bool WasDragged() => _ignoreClick;

    // ---------------------------------------------------------------- 卡片：换分组、排序、多选

    /// <param name="Group">放进哪一段。</param>
    /// <param name="Beside">放在它旁边；null 表示放到这一段的最后。</param>
    sealed record CardSlot(string Group, Guid? Beside, bool After);

    readonly State<HashSet<Guid>> _selectedCards = new([]);
    readonly State<List<Guid>> _draggingCards = new([]);
    readonly State<CardSlot?> _cardSlot = new(null);
    readonly State<bool> _newGroupTarget = new(false);
    readonly State<List<Guid>?> _newGroupFor = new(null); // 正在给它们的新分组起名字
    readonly State<string> _newGroupName = new("");
    readonly Ref<Element> _newGroupZone = new();
    ConnectionProfile? _grabbedCard;
    string _grabbedFrom = "";
    Point _grabbedCardAt;

    static string GroupBoxId(string group) => "group-box-" + group;
    static string CardId(ConnectionProfile profile) => "card-" + profile.Id;

    string GroupClass(string group) => _cardSlot.Value is { Beside: null } slot && slot.Group == group ? "group target" : "group";

    string CardClass(ConnectionProfile profile) => "card" + (_draggingCards.Value.Contains(profile.Id) ? " dragging" : "")
        + (_selectedCards.Value.Contains(profile.Id) ? " chosen" : "")
        + (_cardSlot.Value is { } slot && slot.Beside == profile.Id ? slot.After ? " slot-after" : " slot-before" : "");

    /// <summary>按着 Ctrl 或 Command 点是多选，否则连接。</summary>
    void ClickCard(ConnectionProfile profile, KeyModifiers modifiers)
    {
        if (WasDragged()) return;
        if ((modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0)
        {
            _selectedCards.Value = [];
            ConnectTo(profile);
            return;
        }
        HashSet<Guid> next = [.. _selectedCards.Value];
        if (!next.Remove(profile.Id)) next.Add(profile.Id);
        _selectedCards.Value = next;
    }

    void GrabCard(PointerEvent e, ConnectionProfile profile, string group)
    {
        _ignoreClick = false;
        if (e.Button == PointerButtons.Left) (_grabbedCard, _grabbedFrom, _grabbedCardAt) = (profile, group, e.Position);
    }

    void MoveCard(PointerEvent e)
    {
        if (_grabbedCard is not { } card || e.CurrentTarget is not Element list) return;
        if ((e.Buttons & PointerButtons.Left) == 0) { CancelCard(); return; }
        if (_draggingCards.Value.Count == 0)
        {
            if (!IsBeyondThreshold(_grabbedCardAt, e.Position)) return;
            Capture(list, e);
            // 拖的是选中的之一时一起拖，保持列表里的先后
            _draggingCards.Value = _selectedCards.Value.Contains(card.Id) ? [.. _profiles.Value.Select(p => p.Id).Where(_selectedCards.Value.Contains)] : [card.Id];
        }
        e.StopPropagation();
        var at = e.Position;
        FindSlot(list, at);
        _scroller.Over(list, at, () => FindSlot(list, at));
    }

    void FindSlot(Element list, Point at)
    {
        _newGroupTarget.Value = _newGroupZone.Current?.GetBoundingClientRect().Contains(at) == true;
        var groups = VisibleGroups;
        var box = !_newGroupTarget.Value && list.GetBoundingClientRect().Contains(at) ? list.Children.FirstOrDefault(c => c.GetBoundingClientRect().Contains(at)) : null;
        var group = box is null ? null : groups.Find(g => GroupBoxId(g.Name) == box.Id);
        _hover.Over(group is not null && !IsExpanded(group.Name) ? group.Name : null, () => ToggleGroup(group!.Name)); // 停一会儿展开折叠的分组
        _cardSlot.Value = group is null ? null : SlotIn(group, box!, at);
    }

    CardSlot? SlotIn(ProfileGroup group, Element box, Point at)
    {
        foreach (var (_, profile) in group.Items)
        {
            if (Search(box, CardId(profile)) is not { } element || element.GetBoundingClientRect() is var card && !card.Contains(at)) continue;
            return _draggingCards.Value.Contains(profile.Id) ? null : new(group.Name, profile.Id, at.X > card.X + card.Width / 2);
        }
        return group.Name == _grabbedFrom ? null : new(group.Name, null, false);
    }

    void DropCard(PointerEvent e)
    {
        var (moving, slot, creates) = (_draggingCards.Value, _cardSlot.Value, _newGroupTarget.Value);
        CancelCard();
        if (moving.Count == 0) return;
        if (creates) (_newGroupName.Value, _newGroupFor.Value) = ("", moving);
        else if (slot is not null) Place(moving, slot);
    }

    void Place(List<Guid> moving, CardSlot slot)
    {
        List<ConnectionProfile> rest = [.. _profiles.Value.Where(p => !moving.Contains(p.Id))];
        // 收藏的电脑只显示在“收藏”里，所以拖到别的分组就是取消收藏；拖到“收藏”时保留原来的分组
        var moved = _profiles.Value.Where(p => moving.Contains(p.Id))
            .Select(p => slot.Group == Favorites ? p with { IsFavorite = true } : p with { IsFavorite = false, Group = slot.Group });
        int index = slot.Beside is { } beside ? rest.FindIndex(p => p.Id == beside) : -1;
        rest.InsertRange(index < 0 ? rest.Count : slot.After ? index + 1 : index, moved);
        if (Store(rest)) _selectedCards.Value = [];
    }

    void CreateGroup()
    {
        string name = _newGroupName.Value.Trim();
        if (name.Length == 0 || _newGroupFor.Value is not { } moving) return;
        _newGroupFor.Value = null;
        Place(moving, new(GroupNames.Find(g => g.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name, null, false));
    }

    void GroupKey(KeyEvent e)
    {
        if (e.Key == "Escape") _newGroupFor.Value = null;
    }

    void CancelCard(bool held = false)
    {
        if (_draggingCards.Value.Count > 0)
        {
            IgnoreClick(held);
            ReleaseCapture();
            _scroller.Stop();
            _hover.Cancel();
        }
        (_grabbedCard, _draggingCards.Value, _cardSlot.Value, _newGroupTarget.Value) = (null, [], null, false);
    }
}
