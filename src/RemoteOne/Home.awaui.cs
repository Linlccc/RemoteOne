using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

internal enum SectionKind { All, Favorites, Recent, Group, Credentials, Settings }

/// <summary>主页左边选中的一项。</summary>
internal sealed record Section(SectionKind Kind, string Group = "");

/// <summary>主页：左边是分类，右边是电脑、凭证或设置。</summary>
public sealed partial class Home
{
    /// <summary>列表里的一段。<paramref name="Name"/> 为空表示没有分组的电脑。</summary>
    sealed record ProfileGroup(string Name, List<(int Index, ConnectionProfile Profile)> Items);

    /// <summary>收藏单独成段。名字以空格开头，不会和用户的分组重名：分组保存时去掉了首尾空格。</summary>
    internal const string Favorites = " 收藏";

    public Shell Shell { get; set; } = null!;
    Workspace Workspace => Shell.Workspace;

    readonly State<ConnectionProfile?> _menuFor = new(null);

    protected override void OnUnmount()
    {
        Shell.CancelCards = null;
        _scroller.Stop();
        _hover.Cancel();
    }

    // ---------------------------------------------------------------- 左边的分类

    static string Count(int count) => count > 0 ? count.ToString() : "";

    static string NavId(string group) => "nav-group-" + group;

    string NavClass(SectionKind kind, string group = "")
    {
        bool isOn = Shell.Section.Kind == kind && Shell.Section.Group.Equals(group, StringComparison.OrdinalIgnoreCase);
        bool isTarget = _navTarget.Value is { } target && target == (kind == SectionKind.Favorites ? Favorites : kind == SectionKind.Group ? group : null);
        return "nav" + (isOn ? " on" : "") + (isTarget ? " target" : "");
    }

    static bool IsIn(ConnectionProfile profile, string group) => profile.Group.Equals(group, StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- 列表

    /// <summary>
    /// 符合搜索的电脑。“全部”里收藏的在最前面，其余按分组名排列，没有分组的在最后；组内保持列表的顺序，可以拖动调整。
    /// 其他分类只有一段。
    /// </summary>
    List<ProfileGroup> VisibleGroups
    {
        get
        {
            var found = Workspace.Search(Shell.Search.Value);
            var items = Workspace.Profiles.Index().Where(p => found.Contains(p.Item));
            var section = Shell.Section;
            List<(int, ConnectionProfile)> only;
            switch (section.Kind)
            {
                case SectionKind.Favorites: only = [.. items.Where(p => p.Item.IsFavorite)]; break;
                case SectionKind.Group: only = [.. items.Where(p => IsIn(p.Item, section.Group))]; break;
                case SectionKind.Recent:
                    var used = Workspace.Settings.LastUsed;
                    only = [.. items.Where(p => used.ContainsKey(p.Item.Id)).OrderByDescending(p => used[p.Item.Id])];
                    break;
                default:
                    return [.. items.GroupBy(p => p.Item.IsFavorite ? Favorites : p.Item.Group, StringComparer.OrdinalIgnoreCase)
                        .OrderBy(g => g.Key != Favorites).ThenBy(g => g.Key.Length == 0).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
                        .Select(g => new ProfileGroup(g.Key, [.. g]))];
            }
            return only.Count == 0 ? [] : [new(section.Kind == SectionKind.Favorites ? Favorites : section.Group, only)];
        }
    }

    string NothingHere => IsSearching ? "没有找到匹配的电脑" : Shell.Section.Kind switch
    {
        SectionKind.Favorites => "还没有收藏。把鼠标移到电脑上，点星号就会放到这里。",
        SectionKind.Recent => "连接过的电脑会出现在这里。",
        _ => "这个分组里没有电脑了。",
    };

    bool IsSearching => !string.IsNullOrWhiteSpace(Shell.Search.Value);

    bool ShowsLive => Shell.Section.Kind == SectionKind.All && !IsSearching;

    /// <summary>搜索时总是展开，免得结果藏在折叠的分组里。</summary>
    bool IsExpanded(string group) => IsSearching || Shell.Section.Kind != SectionKind.All || !Workspace.Settings.CollapsedGroups.Contains(group, StringComparer.OrdinalIgnoreCase);

    void ToggleGroup(string group)
    {
        if (IsSearching) return;
        Workspace.Change(s => s with
        {
            CollapsedGroups = IsExpanded(group) ? [.. s.CollapsedGroups, group] : [.. s.CollapsedGroups.Where(g => !g.Equals(group, StringComparison.OrdinalIgnoreCase))],
        });
    }

    void ToggleFavorite(ConnectionProfile profile) => Workspace.Store(profile with { IsFavorite = !profile.IsFavorite });

    SessionTab? TabOf(ConnectionProfile profile) => Workspace.Tabs.LastOrDefault(t => t.Profile.Id == profile.Id);

    static string StateDot(SessionTab tab) => Shell.DotOf(tab) is { Length: > 0 } dot ? dot : "dot";

    void ShowTab(SessionTab tab)
    {
        var shell = Workspace.Windows.Value.Find(w => w.Tabs.Contains(tab));
        shell?.SwitchTo(tab);
        if (shell != Shell) shell?.BringToFront();
    }

    internal static string NameOf(RemoteProtocol protocol) => protocol.ToString().ToUpperInvariant();

    string LastUsed(ConnectionProfile profile) => Workspace.Settings.LastUsed.TryGetValue(profile.Id, out var at) ? Ago(at, DateTimeOffset.Now) : "";

    internal static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var (day, today) = (at.ToLocalTime().Date, now.ToLocalTime().Date);
        return (now - at).TotalMinutes < 1 ? "刚刚"
            : (now - at).TotalHours < 1 ? $"{(int)(now - at).TotalMinutes} 分钟前"
            : day == today ? $"今天 {at.ToLocalTime():HH:mm}"
            : day == today.AddDays(-1) ? "昨天"
            : (today - day).Days < 7 ? $"{(today - day).Days} 天前"
            : day.Year == today.Year ? $"{day.Month} 月 {day.Day} 日" : $"{day:yyyy-MM-dd}";
    }

    /// <summary>在搜索框按回车：只剩一台时连接它，都不匹配而又像地址时直接连接。</summary>
    void Submit()
    {
        if (!IsSearching) return;
        var found = VisibleGroups.SelectMany(g => g.Items).ToList();
        if (found is [var only]) Shell.Open(only.Profile);
        else if (found.Count == 0 && Workspace.Quick(Shell.Search.Value) is [var quick, ..]) Shell.Open(quick);
    }

    void SearchKey(KeyEvent e)
    {
        if (e.Key == "Escape") Shell.Search.Value = "";
    }

    // ---------------------------------------------------------------- 菜单

    bool HasSshConfig => File.Exists(Core.Ssh.SshConfig.PathIn(Workspace.SshDirectory));

    List<ArcMenuItem> TransferMenu =>
    [
        new("import", "导入文件…", Icon: Icons.Import, OnClick: Shell.ImportFiles),
        .. HasSshConfig ? [new ArcMenuItem("import-ssh-config", "从 SSH 配置导入…", Icon: Icons.Command, OnClick: Shell.OpenSshConfig)] : Array.Empty<ArcMenuItem>(),
        ArcMenuItem.Separator("transfer-line"),
        new("export", "导出…", Icon: Icons.Export, IsEnabled: Workspace.Profiles.Count + Workspace.Credentials.Count > 0, OnClick: () => Shell.Show(new ExportRequest(OnlyCredentials: false))),
    ];

    /// <summary>一台电脑的菜单；右键点在选中的几台之一上时，对它们一起操作。</summary>
    List<ArcMenuItem> RowMenu(ConnectionProfile? old, bool fromContext)
    {
        if (old is null || Workspace.Profiles.Find(p => p.Id == old.Id) is not { } profile) return [];
        List<ConnectionProfile> targets = fromContext && _selected.Value.Contains(profile.Id) ? [.. Workspace.Profiles.Where(p => _selected.Value.Contains(p.Id))] : [profile];
        HashSet<Guid> ids = [.. targets.Select(p => p.Id)];
        bool isOne = targets.Count == 1;
        List<ArcMenuItem> groups =
        [
            .. Workspace.Groups.Select(g => new ArcMenuItem("move-" + g, g, IsEnabled: targets.Exists(p => !IsIn(p, g)), OnClick: () => MoveTo(ids, g))),
            new("move-none", "不分组", IsEnabled: targets.Exists(p => p.Group.Length > 0), OnClick: () => MoveTo(ids, "")),
            ArcMenuItem.Separator("move-line"),
            new("move-new", "新分组…", OnClick: () => NameNewGroup([.. ids])),
        ];
        List<ArcMenuItem> items = [];
        if (isOne)
        {
            items.Add(new("open", TabOf(profile) is { Session: not null } ? "切换过去" : "连接", Icon: Icons.Of(profile.Protocol), OnClick: () => Shell.Open(profile)));
            items.Add(new("edit", "修改…", Icon: Icons.Edit, OnClick: () => Shell.Show(new EditRequest(profile))));
            items.Add(new("copy-profile", "复制一份", Icon: Icons.Duplicate, OnClick: () => Copy(profile)));
            if (profile.MacAddress.Length > 0) items.Add(new("wake-profile", "唤醒", Icon: Icons.Wake, OnClick: () => Workspace.Wake(profile.MacAddress)));
            items.Add(ArcMenuItem.Separator("open-line"));
        }
        bool adds = targets.Exists(p => !p.IsFavorite);
        items.Add(new("favorite", adds ? "收藏" : "取消收藏", Icon: Icons.Star, OnClick: () => Workspace.Store([.. Workspace.Profiles.Select(p => ids.Contains(p.Id) ? p with { IsFavorite = adds } : p)])));
        items.Add(ArcMenuItem.Submenu("移到分组", groups, "move", Icons.Folder));
        if (isOne && profile.Protocol == RemoteProtocol.Rdp) items.Add(new("export-rdp", "导出 .rdp…", Icon: Icons.Export, OnClick: () => Shell.ExportRdp(profile)));
        items.Add(ArcMenuItem.Separator("delete-line"));
        items.Add(new("delete", isOne ? "删除" : $"删除 {targets.Count} 台", Icon: Icons.Delete, Danger: true, OnClick: () => { _selected.Value = []; Workspace.Delete(ids); }));
        return items;
    }

    void MoveTo(HashSet<Guid> ids, string group)
    {
        if (Workspace.Store([.. Workspace.Profiles.Select(p => ids.Contains(p.Id) ? p with { Group = group } : p)])) _selected.Value = [];
    }

    void Copy(ConnectionProfile profile)
    {
        List<ConnectionProfile> next = [.. Workspace.Profiles];
        next.Insert(next.IndexOf(profile) + 1, profile with { Id = Guid.NewGuid(), Name = profile.DisplayName + " 副本", IsFavorite = false });
        Workspace.Store(next);
    }

    // ---------------------------------------------------------------- 拖文件进来导入

    readonly State<bool> _importTarget = new(false);

    /// <summary>对话框开着时不接收，免得填到一半的内容被导入的结果打断。</summary>
    bool CanImport(DragEvent e) => !Shell.HasDialog && e.Data.Files.Count > 0;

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
            await Shell.Import(e.Data.Files);
        }
        catch (Exception error) { Workspace.Warn("导入失败：" + error.Message); }
    }
}
