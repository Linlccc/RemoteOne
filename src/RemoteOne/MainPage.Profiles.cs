using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>主页的电脑列表：搜索、分组和收藏。</summary>
public sealed partial class MainPage
{
    /// <summary>列表里的一段。<paramref name="Name"/> 为空表示没有分组的电脑。</summary>
    sealed record ProfileGroup(string Name, List<(int Index, ConnectionProfile Profile)> Items);

    /// <summary>收藏单独成段。名字以空格开头，不会和用户的分组重名：分组保存时去掉了首尾空格。</summary>
    const string Favorites = " 收藏";

    readonly State<string> _search = new(""), _group = new("");
    readonly State<List<string>> _collapsed = new([]);

    /// <summary>已有的分组名，忽略大小写合并。</summary>
    List<string> GroupNames =>
        [.. _profiles.Value.Select(p => p.Group).Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>符合搜索的电脑，收藏的在最前面，其余按分组名排列，没有分组的在最后；组内保持添加的顺序。</summary>
    List<ProfileGroup> VisibleGroups =>
        [.. _profiles.Value.Index().Where(p => Matches(p.Item))
            .GroupBy(p => p.Item.IsFavorite ? Favorites : p.Item.Group, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key != Favorites).ThenBy(g => g.Key.Length == 0).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new ProfileGroup(g.Key, [.. g]))];

    /// <summary>空格隔开的每个词都要出现在名称、地址、用户名或分组里。</summary>
    bool Matches(ConnectionProfile profile) =>
        _search.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(word =>
            new[] { profile.Name, profile.Host, profile.Username, profile.Group }.Any(text => text.Contains(word, StringComparison.CurrentCultureIgnoreCase)));

    bool IsSearching => !string.IsNullOrWhiteSpace(_search.Value);

    /// <summary>搜索时总是展开，免得结果藏在折叠的分组里。</summary>
    bool IsExpanded(string group) => IsSearching || !_collapsed.Value.Contains(group, StringComparer.OrdinalIgnoreCase);

    void ToggleGroup(string group)
    {
        if (IsSearching) return;
        _collapsed.Value = IsExpanded(group)
            ? [.. _collapsed.Value, group]
            : [.. _collapsed.Value.Where(g => !g.Equals(group, StringComparison.OrdinalIgnoreCase))];
        _viewSettings.Save(new() { CollapsedGroups = _collapsed.Value });
    }

    void ToggleFavorite(ConnectionProfile profile) => Store(profile with { IsFavorite = !profile.IsFavorite });

    static string AddressOf(ConnectionProfile p) =>
        p.Port == ConnectionProfile.DefaultPort(p.Protocol) ? p.Host : $"{p.Host}:{p.Port}";

    string DetailsOf(ConnectionProfile p)
    {
        string account = _credentials.Value.Find(c => c.Id == p.CredentialId)?.Username ?? p.Username;
        return p.Protocol.ToString().ToUpperInvariant() + (account.Length > 0 ? " · " + account : "");
    }

    static string TileClass(RemoteProtocol protocol) => protocol switch
    {
        RemoteProtocol.Rdp => "tile",
        RemoteProtocol.Vnc => "tile vnc",
        _ => "tile ssh",
    };

    SessionTab? TabOf(ConnectionProfile profile) => _tabs.Value.FindLast(t => t.Profile.Id == profile.Id);

    static string DotClass(SessionTab tab) =>
        tab.Session is null && tab.Retry.Length == 0 ? "dot off" : tab.Status.Length > 0 ? "dot busy" : "dot";

    /// <summary>在搜索框按回车：只剩一台时直接连接。</summary>
    void ConnectFound()
    {
        if (IsSearching && VisibleGroups is [{ Items: [var only] }]) ConnectTo(only.Profile);
    }
}
