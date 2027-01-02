using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteOne.Core;

/// <summary>
/// 第一次运行时，把 0.3 及以前的连接和凭证搬进新的库。旧文件只读不改，密码文件两边通用。
/// 旧版每种协议存一条，这里把地址相同的合成一台设备。
/// </summary>
public static partial class OldData
{
    internal sealed record Connection(
        Guid Id, string? Name, string? Group, bool IsFavorite, string? Protocol, string? Host, int Port, string? Username, string? Domain, Guid? CredentialId, string? KeyFile,
        Guid? JumpId, string? MacAddress, List<PortForward>? Forwards);

    [JsonSourceGenerationOptions(UseStringEnumConverter = true)]
    [JsonSerializable(typeof(List<Connection>))]
    [JsonSerializable(typeof(List<Account>))]
    sealed partial class OldJson : JsonSerializerContext;

    /// <summary>没有旧数据或读不懂时返回 null。</summary>
    public static Library? Read(string directory)
    {
        try
        {
            var connections = Load(Path.Combine(directory, "connections.json"), OldJson.Default.ListConnection);
            if (connections is not { Count: > 0 }) return null;
            var old = new Library { Accounts = Load(Path.Combine(directory, "credentials.json"), OldJson.Default.ListAccount) ?? [] };
            foreach (var c in connections)
            {
                if (string.IsNullOrWhiteSpace(c.Host) || c.Port is < 1 or > 65535) continue;
                var way = c.Protocol switch { "Vnc" => Way.Vnc, "Ssh" => Way.Shell, _ => Way.Rdp };
                var account = c.CredentialId;
                if (account is null && c.KeyFile is { Length: > 0 } key)
                {
                    var keyed = new Account { Username = c.Username ?? "", KeyFile = key };
                    old = old.Put(keyed);
                    account = keyed.Id;
                }
                var options = Device.NewOptions(way) with { Port = c.Port, Username = c.Username ?? "", Domain = c.Domain ?? "" };
                if (options is SshWay ssh) options = ssh with { Forwards = c.Forwards ?? [] };
                old = old.Put(new Device
                {
                    Id = c.Id, Name = c.Name ?? "", Address = c.Host, Tags = c.Group is { Length: > 0 } group ? [group] : [], IsPinned = c.IsFavorite, AccountId = account,
                    ViaId = c.JumpId, MacAddress = c.MacAddress ?? "", System = Guess(c.Name ?? "", way),
                }.With(way, options));
            }
            var merged = new Library().Merge(old, out _, out _);
            return merged with { Devices = [.. merged.Devices.Select((d, i) => d with { Tint = i % Device.TintCount })] };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>旧数据没有记是什么系统，先按名称猜，只影响图标和快捷按钮。</summary>
    static SystemKind Guess(string name, Way way) =>
        new[] { "mac", "苹果" }.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase)) ? SystemKind.Mac
        : new[] { "linux", "ubuntu", "debian", "fedora" }.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase)) ? SystemKind.Linux
        : way == Way.Rdp ? SystemKind.Windows : SystemKind.Unknown;

    static T? Load<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class =>
        File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), type) : null;
}
