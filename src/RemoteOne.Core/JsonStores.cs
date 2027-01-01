using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteOne.Core;

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(List<ConnectionProfile>))]
[JsonSerializable(typeof(List<SavedCredential>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<Guid, byte[]>))]
[JsonSerializable(typeof(ViewSettings))]
[JsonSerializable(typeof(ExportPackage))]
[JsonSerializable(typeof(EncryptedPackage))]
internal sealed partial class StoreJson : JsonSerializerContext;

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

public sealed class ProfileStore(string path)
{
    public List<ConnectionProfile> Load() =>
        File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(path), StoreJson.Default.ListConnectionProfile) ?? []
            : [];

    public void Save(List<ConnectionProfile> profiles) =>
        StoreFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(profiles, StoreJson.Default.ListConnectionProfile));
}

/// <summary>界面上次的样子。</summary>
public sealed record ViewSettings
{
    public List<string> CollapsedGroups { get; init; } = [];

    /// <summary>命令行的字号，0 表示默认。</summary>
    public int TerminalFontSize { get; init; }

    public TerminalLook Terminal { get; init; } = new();

    /// <summary>命令行里点一下就输入的命令。</summary>
    public List<Snippet> Snippets { get; init; } = [];

    public AppearanceMode Appearance { get; init; }

    /// <summary>电脑用卡片显示，否则是列表。</summary>
    public bool ShowsCards { get; init; }

    /// <summary>还连着时关掉主窗口也不问。</summary>
    public bool ClosesWithoutAsking { get; init; }

    /// <summary>每台电脑上次连接的时间，用来列出最近用过的。</summary>
    public Dictionary<Guid, DateTimeOffset> LastUsed { get; init; } = [];
}

public enum AppearanceMode { System, Light, Dark }

public enum TerminalCursor { Default, Block, Bar, Underline }

/// <summary>命令行的外观和习惯，对所有 SSH 连接有效。</summary>
public sealed record TerminalLook
{
    /// <summary>配色的名字，空表示默认。</summary>
    public string Theme { get; init; } = "";

    /// <summary>字体，空表示用系统自带的等宽字体。</summary>
    public string Font { get; init; } = "";
    public TerminalCursor Cursor { get; init; }

    /// <summary>往回能看多少行，0 表示默认；新打开的连接才用它。</summary>
    public int Scrollback { get; init; }

    /// <summary>选中文字就复制。</summary>
    public bool CopyOnSelect { get; init; }
}

public sealed record Snippet(string Name, string Command);

/// <summary>只影响显示，读写失败都不打扰用户。</summary>
public sealed class ViewSettingsStore(string path)
{
    public ViewSettings Load()
    {
        try { return JsonSerializer.Deserialize(File.ReadAllBytes(path), StoreJson.Default.ViewSettings) is { CollapsedGroups: not null, Terminal: { Theme: not null, Font: not null }, Snippets: not null, LastUsed: not null } saved ? saved : new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save(ViewSettings settings)
    {
        try { StoreFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(settings, StoreJson.Default.ViewSettings)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>凭证里除密码以外的部分。</summary>
public sealed class CredentialStore(string path)
{
    public List<SavedCredential> Load() =>
        File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(path), StoreJson.Default.ListSavedCredential) ?? []
            : [];

    public void Save(List<SavedCredential> credentials) =>
        StoreFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(credentials, StoreJson.Default.ListSavedCredential));
}

/// <summary>用户确认过的服务器证书、SSH 服务器密钥和 Mac 公钥的指纹（首次使用即信任，之后变化要重新确认）。</summary>
public sealed class CertificateTrustStore(string path)
{
    static readonly Lock _gate = new(); // 多个实例可能指向同一个文件

    public string? Find(string endpoint)
    {
        lock (_gate) return Load().GetValueOrDefault(endpoint);
    }

    public void Trust(string endpoint, string fingerprint)
    {
        lock (_gate)
        {
            var all = Load();
            all[endpoint] = fingerprint;
            StoreFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(all, StoreJson.Default.DictionaryStringString));
        }
    }

    public void Remove(string endpoint)
    {
        lock (_gate)
        {
            var all = Load();
            if (all.Remove(endpoint)) StoreFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(all, StoreJson.Default.DictionaryStringString));
        }
    }

    /// <summary>证书记录的键。同一台电脑的不同端口是不同的服务，分开记录。</summary>
    /// <param name="via">经哪台 SSH 服务器去连；直接连时为空。</param>
    public static string Endpoint(string host, int port, string via = "") => $"{host.ToLowerInvariant()}:{port}" + (via.Length > 0 ? " via " + via : "");

    public static string SshEndpoint(string host, int port) => "ssh://" + Endpoint(host, port);

    /// <summary>Mac“屏幕共享”的公钥。</summary>
    public static string MacEndpoint(string host, int port, string via = "") => "mac://" + Endpoint(host, port, via);

    Dictionary<string, string> Load() =>
        File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(path), StoreJson.Default.DictionaryStringString) ?? []
            : [];
}
