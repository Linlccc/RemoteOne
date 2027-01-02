using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Ui;

namespace RemoteOne;

/// <summary>设备墙：上面一个输入框既搜索也连接，下面每台设备一张卡片。</summary>
public sealed partial class Wall
{
    public Shell Shell { get; set; } = null!;

    Workspace Workspace => Shell.Workspace;
    Library Library => Workspace.Library;

    readonly State<string> _text = new(""), _newTag = new("");
    readonly State<string?> _tag = new(null);
    readonly State<bool> _focused = new(false), _nearby = new(false);
    readonly State<int> _index = new(0);
    readonly State<List<Guid>> _picked = new([]);
    readonly Ref<Element> _grid = new(), _scroll = new();
    readonly Ref<ScanCard> _scan = new();

    protected override void OnMount()
    {
        Workspace.WatchPresence(action => Root?.Host?.Dispatcher?.Post(action), on: true);
        FocusOmni();
    }

    protected override void OnUnmount()
    {
        Workspace.WatchPresence(_ => { }, on: false);
        Shell.CancelCards = null;
    }

    internal void FocusOmni() => Root?.Host?.Dispatcher?.Post(() => AskCard.Find(Root!.RootElement, "omni")?.Focus());

    void Type(string text) => (_text.Value, _index.Value) = (text, 0);

    bool IsTag(string tag) => tag.Equals(_tag.Value, StringComparison.OrdinalIgnoreCase);

    List<Device> Devices => Workspace.Search(_text.Value, _tag.Value is { } tag && Library.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase) ? tag : null);

    /// <summary>输入的是一个还没有的地址。</summary>
    QuickTarget? Target => Workspace.Recognize(_text.Value);

    Device? Selected => Devices is { Count: > 0 } devices ? devices[Math.Clamp(_index.Value, 0, devices.Count - 1)] : null;

    void ToggleNearby() => _nearby.Value = !_nearby.Value;

    // ---------------------------------------------------------------- 按键

    void OnKey(KeyEvent e)
    {
        if (Shell.Inspected is not null && e.Key == "Escape") { Shell.Inspect(null); e.PreventDefault(); return; }
        if (!_focused.Value) return;
        bool details = (e.Modifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != 0;
        switch (e.Key)
        {
            case "Enter" when Target is not null: _scan.Current?.Go(); break;
            case "Enter" when Selected is { } device:
                if (details) Shell.Inspect(device.Id);
                else Shell.Open(device);
                break;
            case "ArrowDown": Move(0, 1); break;
            case "ArrowUp": Move(0, -1); break;
            // 在文字中间时方向键还是移动光标
            case "ArrowRight" when _text.Value.Length == 0: Move(1, 0); break;
            case "ArrowLeft" when _text.Value.Length == 0: Move(-1, 0); break;
            case "Escape" when _picked.Value.Count > 0: ClearPicked(); break;
            case "Escape" when _text.Value.Length > 0: Type(""); break;
            default: return;
        }
        e.PreventDefault();
    }

    /// <summary>往一个方向找最近的卡片；卡片大小不一，所以按实际位置找。</summary>
    void Move(int dx, int dy)
    {
        var devices = Devices;
        if (devices.Count == 0 || Selected is not { } selected) return;
        List<Rect?> boxes = [.. devices.Select(d => AskCard.Find(_grid.Current!, $"cell-{d.Id}")?.GetBoundingClientRect())];
        if (boxes[devices.IndexOf(selected)] is not { } from) return;
        var (x, y) = (from.X + from.Width / 2, from.Y + from.Height / 2);
        int best = -1;
        float nearest = float.MaxValue;
        for (int i = 0; i < boxes.Count; i++)
        {
            if (boxes[i] is not { } box || devices[i] == selected) continue;
            float along = dx != 0 ? (dx > 0 ? box.X - (from.X + from.Width) : from.X - (box.X + box.Width)) : dy > 0 ? box.Y - (from.Y + from.Height) : from.Y - (box.Y + box.Height);
            if (along < -1) continue;
            float across = dx != 0 ? Math.Abs(box.Y + box.Height / 2 - y) : Math.Abs(box.X + box.Width / 2 - x);
            if (along + across * 2 >= nearest) continue;
            (nearest, best) = (along + across * 2, i);
        }
        if (best < 0) return;
        _index.Value = best;
        if (_scroll.Current is { ScrollController: { } scroll } && AskCard.Find(_grid.Current!, $"cell-{devices[best].Id}") is { } cell) _ = scroll.ScrollIntoView(cell);
    }

    // ---------------------------------------------------------------- 点卡片

    string CellClass(Device device) => "cell" + (device.IsPinned ? " big" : "") + (_dragging.Value == device.Id ? " dragging" : "");

    /// <summary>点空白处就关上详情。</summary>
    void PressEmpty(PointerEvent e)
    {
        if (Shell.Inspected is null) return;
        for (var element = e.Target as Element; element is not null && element.Id != "wall"; element = element.Parent)
            if (element.Role == Role.Button || element.Id == "omni") return;
        Shell.Inspect(null);
    }

    void Press(Device device, PointerEvent e)
    {
        if (Shell.WasDragged()) return;
        if ((e.Modifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != 0 || _picked.Value.Count > 0) Toggle(device);
        else Shell.Open(device);
    }

    void Toggle(Device device) => _picked.Value = _picked.Value.Contains(device.Id) ? [.. _picked.Value.Where(id => id != device.Id)] : [.. _picked.Value, device.Id];

    void ClearPicked() => _picked.Value = [];

    void OpenPicked()
    {
        var devices = Library.Devices.FindAll(d => _picked.Value.Contains(d.Id));
        ClearPicked();
        foreach (var device in devices) Shell.Open(device);
    }

    void ChangePicked(Func<Device, Device> change)
    {
        var picked = _picked.Value;
        Workspace.Save(Library with { Devices = [.. Library.Devices.Select(d => picked.Contains(d.Id) ? change(d) : d)] });
    }

    void PinPicked()
    {
        bool pins = Library.Devices.Exists(d => _picked.Value.Contains(d.Id) && !d.IsPinned);
        ChangePicked(d => d with { IsPinned = pins });
        ClearPicked();
    }

    void TagPicked()
    {
        if (_newTag.Value.Trim() is not { Length: > 0 } tag) return;
        ChangePicked(d => d.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase) ? d : d with { Tags = [.. d.Tags, tag] });
        _newTag.Value = "";
        ClearPicked();
    }

    void DeletePicked()
    {
        Workspace.Delete(_picked.Value);
        ClearPicked();
    }

    List<ArcMenuItem> MenuOf(Device device) =>
    [
        .. device.Ways.Select(w => new ArcMenuItem("open-" + w, $"打开{Say.NameOf(device, w)}", Icon: Icons.Of(w), OnClick: () => Shell.Open(device, w))),
        ArcMenuItem.Separator("line-1"),
        new("details", "详情", Icon: ArcIcons.Info, OnClick: () => Shell.Inspect(device.Id)),
        new("pin", device.IsPinned ? "不再固定" : "固定", Icon: ArcIcons.Pin, OnClick: () => Workspace.Change(device.Id, d => d with { IsPinned = !d.IsPinned })),
        new("pick", "选择", Icon: ArcIcons.Check, OnClick: () => Toggle(device)),
        .. device.MacAddress.Length > 0 ? [new ArcMenuItem("wake", "唤醒", Icon: Icons.Power, OnClick: () => Workspace.Wake(device))] : Array.Empty<ArcMenuItem>(),
        new("copy-address", "复制地址", Icon: ArcIcons.Copy, OnClick: () => _ = Root?.Host?.Window.Clipboard?.SetTextAsync(device.Address)),
        ArcMenuItem.Separator("line-2"),
        new("delete", "删除", Icon: ArcIcons.Trash2, Danger: true, OnClick: () => Workspace.Delete([device.Id])),
    ];

    List<ArcMenuItem> SceneMenu(Scene scene) =>
    [
        new("open-scene", "打开", Icon: ArcIcons.Play, OnClick: () => Shell.Open(scene)),
        new("rename-scene", "改名", Icon: ArcIcons.Pencil, OnClick: () => Shell.Ask(shell => new NameCard { Shell = shell, Title = "现场的名字", Value = scene.Name, Done = name => Workspace.Save(Library.Put(scene with { Name = name })) })),
        new("delete-scene", "删除", Icon: ArcIcons.Trash2, Danger: true, OnClick: () => DeleteScene(scene)),
    ];

    void DeleteScene(Scene scene)
    {
        if (!Workspace.Save(Library with { Scenes = [.. Library.Scenes.Where(s => s.Id != scene.Id)] })) return;
        Workspace.Tell($"已删除现场“{scene.Name}”", "", "撤销", () => Workspace.Save(Workspace.Library.Put(scene)));
    }

    // ---------------------------------------------------------------- 拖动卡片改顺序

    readonly State<Guid?> _dragging = new(null);
    Device? _grabbed;
    Point _grabbedAt;
    Library? _before;

    void GrabCard(PointerEvent e, Device device)
    {
        Shell.ForgetClick();
        if (e.Button == PointerButtons.Left) (_grabbed, _grabbedAt) = (device, e.Position);
    }

    void MoveCard(PointerEvent e)
    {
        if (_grabbed is not { } device || _grid.Current is not { } grid) return;
        if ((e.Buttons & PointerButtons.Left) == 0) { EndCard(false); return; }
        if (_dragging.Value is null)
        {
            if (!Shell.IsBeyondThreshold(_grabbedAt, e.Position)) return;
            Shell.Capture(grid, e);
            (_dragging.Value, _before) = (device.Id, Library);
            Shell.CancelCards = () => EndCard(held: true);
        }
        var devices = Devices;
        int index = devices.FindIndex(d => d.Id != device.Id && d.IsPinned == device.IsPinned && AskCard.Find(grid, $"cell-{d.Id}")?.GetBoundingClientRect().Contains(e.Position) == true);
        if (index < 0) return;
        List<Device> all = [.. Library.Devices];
        int from = all.FindIndex(d => d.Id == device.Id), to = all.FindIndex(d => d.Id == devices[index].Id);
        if (from < 0 || to < 0) return;
        // 换过去之后自己就在指针下面，不会来回跳；松手时才写文件
        var moved = all[from];
        all.RemoveAt(from);
        all.Insert(to, moved);
        Workspace.Preview(Library with { Devices = all });
    }

    void DropCard(PointerEvent e)
    {
        if (_dragging.Value is not null)
        {
            var (next, before) = (Library, _before!);
            Workspace.Preview(before);
            Workspace.Save(next);
            _before = null;
        }
        EndCard(false);
    }

    void EndCard(bool held)
    {
        if (_dragging.Value is not null)
        {
            if (_before is not null) Workspace.Preview(_before);
            Shell.IgnoreClick(held);
            Shell.ReleaseCapture();
        }
        (_grabbed, _dragging.Value, _before, Shell.CancelCards) = (null, null, null, null);
    }
}
