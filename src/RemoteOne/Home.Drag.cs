using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>拖动电脑：换分组、排序、多选。</summary>
public sealed partial class Home
{
    readonly HoverTimer _hover;
    readonly EdgeScroller _scroller;

    public Home() => (_hover, _scroller) = (new(() => Root?.Host?.Dispatcher), new(() => Root?.Host?.Dispatcher));

    /// <param name="Group">放进哪一段。</param>
    /// <param name="Beside">放在它旁边；null 表示放到这一段的最后。</param>
    sealed record CardSlot(string Group, Guid? Beside, bool After);

    readonly State<HashSet<Guid>> _selected = new([]);
    readonly State<List<Guid>> _dragging = new([]);
    readonly State<CardSlot?> _cardSlot = new(null);
    readonly State<bool> _newGroupTarget = new(false);
    readonly State<string?> _navTarget = new(null); // 拖到了左边的哪一项上
    readonly Ref<Element> _newGroupZone = new();
    ConnectionProfile? _grabbedCard;
    string _grabbedFrom = "";
    Point _grabbedCardAt;

    static string GroupBoxId(string group) => "group-box-" + group;
    internal static string CardId(ConnectionProfile profile) => "card-" + profile.Id;

    string GroupClass(string group) => _cardSlot.Value is { Beside: null } slot && slot.Group == group ? "group target" : "group";

    string CardClass(ConnectionProfile profile) => "item" + (_dragging.Value.Contains(profile.Id) ? " dragging" : "")
        + (_selected.Value.Contains(profile.Id) ? " chosen" : "")
        + (_cardSlot.Value is { } slot && slot.Beside == profile.Id ? slot.After ? " slot-after" : " slot-before" : "");

    /// <summary>按着它点是多选。Mac 上按着 Ctrl 点等于右键。</summary>
    static readonly KeyModifiers s_multiple = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    /// <summary>按着 Ctrl（Mac 上是 Command）点是多选，否则连接。</summary>
    void ClickCard(ConnectionProfile profile, KeyModifiers modifiers)
    {
        if (Shell.WasDragged() || OperatingSystem.IsMacOS() && (modifiers & KeyModifiers.Control) != 0) return;
        if ((modifiers & s_multiple) == 0)
        {
            _selected.Value = [];
            Shell.Open(profile);
            return;
        }
        HashSet<Guid> next = [.. _selected.Value];
        if (!next.Remove(profile.Id)) next.Add(profile.Id);
        _selected.Value = next;
    }

    void GrabCard(PointerEvent e, ConnectionProfile profile, string group)
    {
        Shell.ForgetClick();
        _menuFor.Value = profile; // 右键菜单要知道点的是哪一台
        if (!OperatingSystem.IsMacOS() && e.Button == PointerButtons.Left && (e.Modifiers & KeyModifiers.Control) != 0) e.PreventDefault(); // 这是多选，不打开右键菜单
        if (e.Button == PointerButtons.Left) (_grabbedCard, _grabbedFrom, _grabbedCardAt) = (profile, group, e.Position);
    }

    void MoveCard(PointerEvent e)
    {
        if (_grabbedCard is not { } card || e.CurrentTarget is not Element list) return;
        if ((e.Buttons & PointerButtons.Left) == 0) { CancelCard(); return; }
        if (_dragging.Value.Count == 0)
        {
            if (!Shell.IsBeyondThreshold(_grabbedCardAt, e.Position)) return;
            Shell.Capture(list, e);
            Shell.CancelCards = () => CancelCard(held: true);
            // 拖的是选中的之一时一起拖，保持列表里的先后
            _dragging.Value = _selected.Value.Contains(card.Id) ? [.. Workspace.Profiles.Select(p => p.Id).Where(_selected.Value.Contains)] : [card.Id];
        }
        e.StopPropagation();
        var at = e.Position;
        FindSlot(list, at);
        _scroller.Over(list, at, () => FindSlot(list, at));
    }

    void FindSlot(Element list, Point at)
    {
        _newGroupTarget.Value = _newGroupZone.Current?.GetBoundingClientRect().Contains(at) == true;
        _navTarget.Value = NavAt(at);
        var groups = VisibleGroups;
        var box = !_newGroupTarget.Value && Shell.Section.Kind != SectionKind.Recent && list.GetBoundingClientRect().Contains(at) ? list.Children.FirstOrDefault(c => c.GetBoundingClientRect().Contains(at)) : null;
        var group = box is null ? null : groups.Find(g => GroupBoxId(g.Name) == box.Id);
        _hover.Over(group is not null && !IsExpanded(group.Name) ? group.Name : null, () => ToggleGroup(group!.Name)); // 停一会儿展开折叠的分组
        _cardSlot.Value = group is null ? null : SlotIn(group, box!, at);
    }

    /// <summary>左边可以放下的：收藏和各个分组。</summary>
    string? NavAt(Point at)
    {
        bool IsOver(string id) => Ui.Modal.Find(Root!.RootElement, id)?.GetBoundingClientRect().Contains(at) == true;
        return IsOver("nav-favorites") ? Favorites : Workspace.Groups.Find(g => IsOver(NavId(g)));
    }

    CardSlot? SlotIn(ProfileGroup group, Element box, Point at)
    {
        foreach (var (_, profile) in group.Items)
        {
            if (Ui.Modal.Find(box, CardId(profile)) is not { } element || element.GetBoundingClientRect() is var card && !card.Contains(at)) continue;
            return _dragging.Value.Contains(profile.Id) ? null : new(group.Name, profile.Id, Workspace.Settings.ShowsCards ? at.X > card.X + card.Width / 2 : at.Y > card.Y + card.Height / 2);
        }
        return group.Name == _grabbedFrom ? null : new(group.Name, null, false);
    }

    void DropCard(PointerEvent e)
    {
        var (moving, slot, creates, nav) = (_dragging.Value, _cardSlot.Value, _newGroupTarget.Value, _navTarget.Value);
        CancelCard();
        if (moving.Count == 0) return;
        if (creates) NameNewGroup(moving);
        else if (nav is not null) Place(moving, new(nav, null, false), keepsFavorite: true);
        else if (slot is not null) Place(moving, slot, keepsFavorite: Shell.Section.Kind != SectionKind.All);
    }

    void Place(List<Guid> moving, CardSlot slot, bool keepsFavorite)
    {
        List<ConnectionProfile> rest = [.. Workspace.Profiles.Where(p => !moving.Contains(p.Id))];
        // “全部”里收藏的电脑只显示在“收藏”一段，所以在那里拖到别的分组就是取消收藏；拖到“收藏”时保留原来的分组
        var moved = Workspace.Profiles.Where(p => moving.Contains(p.Id))
            .Select(p => slot.Group == Favorites ? p with { IsFavorite = true } : p with { IsFavorite = keepsFavorite && p.IsFavorite, Group = slot.Group });
        int index = slot.Beside is { } beside ? rest.FindIndex(p => p.Id == beside) : -1;
        rest.InsertRange(index < 0 ? rest.Count : slot.After ? index + 1 : index, moved);
        if (Workspace.Store(rest)) _selected.Value = [];
    }

    void NameNewGroup(List<Guid> moving) => Shell.Show(new NameRequest("新分组", "", name =>
        Place(moving, new(Workspace.Groups.Find(g => g.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name, null, false), keepsFavorite: false)));

    void CancelCard(bool held = false)
    {
        Shell.CancelCards = null;
        if (_dragging.Value.Count > 0)
        {
            Shell.IgnoreClick(held);
            Shell.ReleaseCapture();
            _scroller.Stop();
            _hover.Cancel();
        }
        (_grabbedCard, _dragging.Value, _cardSlot.Value, _newGroupTarget.Value, _navTarget.Value) = (null, [], null, false, null);
    }
}
