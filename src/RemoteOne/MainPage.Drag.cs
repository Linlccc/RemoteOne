using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>主页的拖动：文件拖到终端上传、拖到列表导入、拖到密钥输入框，标签排序，以及卡片换分组。</summary>
public sealed partial class MainPage
{
    // ---------------------------------------------------------------- 拖入文件

    readonly State<bool> _uploadTarget = new(false), _importTarget = new(false);

    void DragUpload(DragEvent e, SessionTab tab)
    {
        bool accepts = tab.Status.Length == 0 && FileBrowser.LocalPaths(e.Data).Count > 0;
        e.Effect = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        _uploadTarget.Value = accepts;
    }

    void DropUpload(DragEvent e, SessionTab tab)
    {
        _uploadTarget.Value = false;
        if (tab.Status.Length == 0) tab.Upload(FileBrowser.LocalPaths(e.Data));
    }

    readonly State<string?> _screenDrop = new(null);

    /// <summary>不能放下时也说明原因。</summary>
    void DragToScreen(DragEvent e, SessionTab tab)
    {
        bool accepts = false;
        string? hint = tab.Status.Length > 0 || FileBrowser.LocalPaths(e.Data).Count == 0 ? null : tab.DropHint(out accepts);
        e.Effect = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        _screenDrop.Value = hint;
    }

    void DropOnScreen(DragEvent e, SessionTab tab)
    {
        _screenDrop.Value = null;
        if (tab.Status.Length > 0) return;
        tab.DropHint(out bool accepts);
        if (!accepts) return;
        var (paths, position) = (FileBrowser.LocalPaths(e.Data), e.Position);
        if (tab.HasFiles) tab.Upload(paths);
        else tab.PasteFiles(paths, () => _screen?.PasteAt(position));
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

    // ---------------------------------------------------------------- 标签排序

    /// <summary>移动这么远才算拖动，点击时手抖不算。</summary>
    internal const float DragThreshold = 6;

    readonly State<SessionTab?> _draggingTab = new(null);
    SessionTab? _grabbedTab;
    float _grabbedX;
    bool _ignoreClick;

    static string TabId(SessionTab tab) => $"tab-item-{tab.Key}";

    string TabClass(SessionTab tab) => "tab" + (tab == _active.Value ? " selected" : "") + (tab == _draggingTab.Value ? " dragging" : "");

    void GrabTab(PointerEvent e, SessionTab tab)
    {
        _ignoreClick = false;
        if (e.Button == PointerButtons.Left) (_grabbedTab, _grabbedX) = (tab, (float)e.Position.X);
    }

    void MoveTab(PointerEvent e)
    {
        if (_grabbedTab is not { } tab || e.CurrentTarget is not Element strip) return;
        if ((e.Buttons & PointerButtons.Left) == 0) { DropTab(e); return; }
        float x = (float)e.Position.X;
        if (_draggingTab.Value is null)
        {
            if (Math.Abs(x - _grabbedX) < DragThreshold) return;
            strip.SetPointerCapture(e.PointerId); // 拖出标签栏也继续跟着
            _draggingTab.Value = tab;
        }
        e.StopPropagation();
        var tabs = _tabs.Value;
        Element[] items = [.. strip.Children];
        if (!items.Select(i => i.Id).SequenceEqual(tabs.Select(TabId))) return; // 刚换过位置，还没重新排版
        int index = tabs.IndexOf(tab);
        if (index < 0) return;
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
        if (_draggingTab.Value is not null)
        {
            IgnoreClick();
            if (e.CurrentTarget is Element strip && strip.HasPointerCapture(e.PointerId)) strip.ReleasePointerCapture(e.PointerId);
        }
        (_grabbedTab, _draggingTab.Value) = (null, null);
    }

    /// <summary>拖完松手不算点击，否则会切换标签、连接电脑，甚至点到关闭按钮。</summary>
    void IgnoreClick()
    {
        _ignoreClick = true;
        Root?.Host?.Dispatcher?.Post(() => _ignoreClick = false); // 松手不一定带来点击，不能留给下一次
    }

    bool WasDragged() => _ignoreClick;

    // ---------------------------------------------------------------- 卡片换分组

    readonly State<Guid?> _draggingCard = new(null);
    readonly State<string?> _cardTarget = new(null); // 拖到了哪一段
    ConnectionProfile? _grabbedCard;
    string _grabbedFrom = "";
    Point _grabbedCardAt;

    static string GroupBoxId(string group) => "group-box-" + group;

    /// <param name="hasGroups">列表没有分段时没有别的地方可放。</param>
    void GrabCard(PointerEvent e, ConnectionProfile profile, bool hasGroups, string group)
    {
        if (hasGroups && e.Button == PointerButtons.Left) (_grabbedCard, _grabbedFrom, _grabbedCardAt) = (profile, group, e.Position);
    }

    void MoveCard(PointerEvent e)
    {
        if (_grabbedCard is not { } card || e.CurrentTarget is not Element list) return;
        if ((e.Buttons & PointerButtons.Left) == 0) { CancelCard(e); return; }
        if (_draggingCard.Value is null)
        {
            if (Math.Abs(e.Position.X - _grabbedCardAt.X) + Math.Abs(e.Position.Y - _grabbedCardAt.Y) < DragThreshold) return;
            list.SetPointerCapture(e.PointerId);
            _draggingCard.Value = card.Id;
        }
        e.StopPropagation();
        var groups = VisibleGroups;
        var box = list.GetBoundingClientRect().Contains(e.Position) ? list.Children.FirstOrDefault(c => c.GetBoundingClientRect().Contains(e.Position)) : null;
        string? target = box is null ? null : groups.Find(g => GroupBoxId(g.Name) == box.Id)?.Name;
        _cardTarget.Value = target == _grabbedFrom ? null : target;
    }

    void DropCard(PointerEvent e)
    {
        var (card, target) = (_grabbedCard, _cardTarget.Value);
        CancelCard(e);
        if (card is null || target is null || _profiles.Value.Find(p => p.Id == card.Id) is not { } profile) return;
        // 收藏的电脑只显示在“收藏”里，所以拖到别的分组就是取消收藏；拖到“收藏”时保留原来的分组
        Store(target == Favorites ? profile with { IsFavorite = true } : profile with { IsFavorite = false, Group = target });
    }

    void CancelCard(PointerEvent e)
    {
        if (_draggingCard.Value is not null)
        {
            IgnoreClick();
            if (e.CurrentTarget is Element list && list.HasPointerCapture(e.PointerId)) list.ReleasePointerCapture(e.PointerId);
        }
        (_grabbedCard, _draggingCard.Value, _cardTarget.Value) = (null, null, null);
    }
}
