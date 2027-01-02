using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteOne.Core;

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true, IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(Library))]
[JsonSerializable(typeof(Preferences))]
[JsonSerializable(typeof(Package))]
[JsonSerializable(typeof(SealedPackage))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<Guid, byte[]>))]
internal sealed partial class StoreJson : JsonSerializerContext;

/// <summary>用户保存的全部内容，写在一个文件里。不可变，改动时换成新的一份。</summary>
public sealed record Library
{
    public int Version { get; init; } = 1;
    public List<Device> Devices { get; init; } = [];
    public List<Account> Accounts { get; init; } = [];
    public List<Scene> Scenes { get; init; } = [];

    public Device? Find(Guid? id) => id is null ? null : Devices.Find(d => d.Id == id);
    public Account? FindAccount(Guid? id) => id is null ? null : Accounts.Find(a => a.Id == id);

    /// <summary>用过的标签，忽略大小写合并。</summary>
    public List<string> Tags => [.. Devices.SelectMany(d => d.Tags).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>加入一台设备，或换掉 Id 相同的那台。</summary>
    public Library Put(Device device) => this with { Devices = Replace(Devices, device, d => d.Id == device.Id) };
    public Library Put(Account account) => this with { Accounts = Replace(Accounts, account, a => a.Id == account.Id) };
    public Library Put(Scene scene) => this with { Scenes = Replace(Scenes, scene, s => s.Id == scene.Id) };

    /// <summary>去掉账户，用它的设备改为每次询问。</summary>
    public Library RemoveAccount(Guid id) => this with
    {
        Accounts = [.. Accounts.Where(a => a.Id != id)],
        Devices = [.. Devices.Select(d => d with
        {
            AccountId = d.AccountId == id ? null : d.AccountId,
            Rdp = d.Rdp?.AccountId == id ? d.Rdp with { AccountId = null } : d.Rdp,
            Vnc = d.Vnc?.AccountId == id ? d.Vnc with { AccountId = null } : d.Vnc,
            Ssh = d.Ssh?.AccountId == id ? d.Ssh with { AccountId = null } : d.Ssh,
        })],
    };

    /// <summary>这种方式登录时用的用户名；没有保存时为空。</summary>
    public string UsernameOf(Device device, Way way) => FindAccount(device.AccountFor(way))?.Username ?? device[way]?.Username ?? "";

    public bool Uses(Device device, Guid account) => device.AccountId == account || device.Ways.Exists(w => device[w]!.AccountId == account);

    /// <summary>
    /// 并入另一份内容。地址和经由都相同的是同一台设备，只补上它还没有的进入方式；自己改过的不动。
    /// 同一种方式的端口或用户名不同时，当作另一台。
    /// </summary>
    public Library Merge(Library other, out int added, out int extended)
    {
        var (result, map) = (this, new Dictionary<Guid, Guid>());
        (added, extended) = (0, 0);
        foreach (var account in other.Accounts)
            if (FindAccount(account.Id) is null) result = result.Put(account);
        foreach (var device in Ordered(other))
        {
            var incoming = device with { ViaId = device.ViaId is { } via && map.TryGetValue(via, out var mapped) ? mapped : null, AccountId = Known(device.AccountId) };
            foreach (var way in incoming.Ways) incoming = incoming.With(way, incoming[way]! with { AccountId = Known(incoming[way]!.AccountId) });
            if (result.Devices.Find(d => d.ViaId == incoming.ViaId && d.Address.Equals(incoming.Address, StringComparison.OrdinalIgnoreCase)
                && incoming.Ways.TrueForAll(w => d[w] is not { } own || own.Port == incoming[w]!.Port && IsSameUser(result.UsernameOf(d, w), other.UsernameOf(incoming, w)))) is not { } known)
            {
                if (result.Find(incoming.Id) is not null) incoming = incoming with { Id = Guid.NewGuid() };
                map[device.Id] = incoming.Id;
                result = result.Put(incoming);
                added++;
                continue;
            }
            map[device.Id] = known.Id;
            var merged = known with
            {
                System = known.System == SystemKind.Unknown ? incoming.System : known.System,
                MacAddress = known.MacAddress.Length > 0 ? known.MacAddress : incoming.MacAddress,
                Rdp = known.Rdp ?? Own(incoming.Rdp), Vnc = known.Vnc ?? Own(incoming.Vnc), Ssh = known.Ssh ?? Own(incoming.Ssh),
            };
            if (merged != known && merged.Ways.Count > known.Ways.Count) extended++;
            result = result.Put(merged);

            // 账户写在设备上，补给别的设备时要写到那种方式自己身上
            T? Own<T>(T? options) where T : WayOptions => options is null || options.AccountId is not null || incoming.AccountId == known.AccountId ? options : options with { AccountId = incoming.AccountId };
        }
        foreach (var scene in other.Scenes)
            if (scene.Layout.Leaves.TrueForAll(l => map.ContainsKey(l.DeviceId)) && !result.Scenes.Exists(s => s.Id == scene.Id))
                result = result.Put(scene with { Layout = Rename(scene.Layout) });
        return result;

        static bool IsSameUser(string a, string b) => a.Length == 0 || b.Length == 0 || a == b;
        Guid? Known(Guid? account) => account is { } id && (FindAccount(id) ?? other.FindAccount(id)) is not null ? id : null;
        SceneNode Rename(SceneNode node) => node.First is null || node.Second is null ? node with { DeviceId = map[node.DeviceId] } : node with { First = Rename(node.First), Second = Rename(node.Second) };
    }

    /// <summary>被经由的排在前面；绕成一圈的按原来的顺序。</summary>
    static List<Device> Ordered(Library library)
    {
        List<Device> result = [];
        foreach (var device in library.Devices) Visit(device, []);
        return result;

        void Visit(Device device, HashSet<Guid> path)
        {
            if (result.Contains(device) || !path.Add(device.Id)) return;
            if (library.Find(device.ViaId) is { } via) Visit(via, path);
            if (!result.Contains(device)) result.Add(device);
        }
    }

    static List<T> Replace<T>(List<T> items, T item, Predicate<T> same)
    {
        List<T> next = [.. items];
        int index = next.FindIndex(same);
        if (index >= 0) next[index] = item;
        else next.Add(item);
        return next;
    }

    /// <summary>手改过或来自别人的文件可能缺东西；缺的当作没有，明显不对的返回 null。</summary>
    internal Library? Checked()
    {
        if (Devices is null || Accounts is null || Scenes is null || Accounts.Contains(null!) || Scenes.Exists(s => s?.Layout is null)) return null;
        foreach (var device in Devices)
        {
            if (device is null || string.IsNullOrWhiteSpace(device.Address) || device.Tags is null || device.Name is null || device.Note is null || device.MacAddress is null || device.FilesPath is null) return null;
            if (device.Ways.Exists(w => device[w]!.Port is < 1 or > 65535)) return null;
        }
        return this;
    }
}

internal static class StoreFile
{
    /// <summary>先写临时文件再替换，避免中途退出留下半个文件。</summary>
    /// <param name="ownerOnly">在 macOS 和 Linux 上只允许当前用户读写。Windows 的用户目录本来就是这样。</param>
    public static void Write(string path, byte[] content, bool ownerOnly = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = $"{path}.{Guid.NewGuid():N}.tmp"; // 同时开着两个 RemoteOne 时不会写到同一个临时文件
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (ownerOnly && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options)) stream.Write(content);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}

/// <summary>只有当前用户能读写的文件。</summary>
public static class PrivateFile
{
    public static void Write(string path, byte[] content) => StoreFile.Write(path, content, ownerOnly: true);
}

public sealed class LibraryStore(string path)
{
    /// <summary>还没有保存过时为 null。内容读不懂时抛 <see cref="JsonException"/>。</summary>
    public Library? Load() => !File.Exists(path) ? null
        : JsonSerializer.Deserialize(File.ReadAllBytes(path), StoreJson.Default.Library)?.Checked() ?? throw new JsonException("内容不完整");

    public void Save(Library library) => StoreFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(library, StoreJson.Default.Library));
}

public enum AppearanceMode { System, Light, Dark }

public enum TerminalCursor { Default, Block, Bar, Underline }

/// <summary>命令行的外观和习惯，对所有设备有效。</summary>
public sealed record TerminalLook
{
    /// <summary>配色的名字，空表示默认。</summary>
    public string Theme { get; init; } = "";

    /// <summary>字体，空表示用系统自带的等宽字体。</summary>
    public string Font { get; init; } = "";

    /// <summary>字号，0 表示默认。</summary>
    public int FontSize { get; init; }
    public TerminalCursor Cursor { get; init; }

    /// <summary>往回能看多少行，0 表示默认；新打开的连接才用它。</summary>
    public int Scrollback { get; init; }

    /// <summary>选中文字就复制。</summary>
    public bool CopyOnSelect { get; init; }
}

public sealed record Snippet(string Name, string Command);

/// <summary>用户的偏好。</summary>
public sealed record Preferences
{
    public AppearanceMode Appearance { get; init; }

    /// <summary>强调色的名字，空表示默认。</summary>
    public string Accent { get; init; } = "";
    public TerminalLook Terminal { get; init; } = new();

    /// <summary>点一下就在命令行里执行的命令。</summary>
    public List<Snippet> Snippets { get; init; } = [];

    /// <summary>隔一会儿看看设备在不在线。</summary>
    public bool ChecksPresence { get; init; } = true;

    /// <summary>把最后看到的画面加密存下来，显示在设备卡片上。</summary>
    public bool KeepsPictures { get; init; } = true;

    /// <summary>还连着时关掉主窗口也不问。</summary>
    public bool ClosesWithoutAsking { get; init; }
}

/// <summary>读写失败都不打扰用户。</summary>
public sealed class PreferencesStore(string path)
{
    public Preferences Load()
    {
        try { return JsonSerializer.Deserialize(File.ReadAllBytes(path), StoreJson.Default.Preferences) is { Accent: not null, Terminal: { Theme: not null, Font: not null }, Snippets: not null } saved ? saved : new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save(Preferences preferences)
    {
        try { StoreFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(preferences, StoreJson.Default.Preferences)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
