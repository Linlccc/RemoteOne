using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RemoteOne.Core.Ssh;

namespace RemoteOne.Core;

/// <summary>导出文件的内容。</summary>
public sealed record Package
{
    public int Version { get; init; } = 1;
    public Library Library { get; init; } = new();

    /// <summary>账户 Id 对应的密码；null 表示用户没有选择导出密码。</summary>
    public Dictionary<Guid, string>? Passwords { get; init; }
}

/// <summary>加密后的导出文件：整个 <see cref="Package"/> 都在密文里，看不到也改不了地址和用户名。</summary>
internal sealed record SealedPackage
{
    const int Iterations = 600_000, SaltSize = 16, NonceSize = 12, TagSize = 16;

    public int SealedVersion { get; init; }
    public byte[] Salt { get; init; } = [];
    public byte[] Nonce { get; init; } = [];
    public byte[] Tag { get; init; } = [];
    public byte[] Data { get; init; } = [];

    public static SealedPackage Seal(byte[] content, string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize), nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] tag = new byte[TagSize], data = new byte[content.Length];
        using var aes = Cipher(password, salt);
        aes.Encrypt(nonce, content, data, tag);
        return new() { SealedVersion = 1, Salt = salt, Nonce = nonce, Tag = tag, Data = data };
    }

    /// <summary>密码不对或内容被改过时返回 null，两种情况无法区分。</summary>
    public byte[]? Open(string password)
    {
        if (SealedVersion != 1 || Salt is not { Length: SaltSize } || Nonce is not { Length: NonceSize } || Tag is not { Length: TagSize } || Data is null)
            throw new JsonException();
        var content = new byte[Data.Length];
        using var aes = Cipher(password, Salt);
        try { aes.Decrypt(Nonce, Data, Tag, content); }
        catch (AuthenticationTagMismatchException) { return null; }
        return content;
    }

    static AesGcm Cipher(string password, byte[] salt) =>
        new(Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32), TagSize);
}

/// <summary>文件是加密的：还没有给密码，或密码不对。</summary>
public sealed class FilePasswordException(string fileName, bool isWrong)
    : Exception(isWrong ? $"密码不对，或 {fileName} 已损坏" : $"{fileName} 需要密码");

/// <summary>搬进来和搬出去：微软远程桌面的 .rdp 文件、系统的 SSH 配置，以及 RemoteOne 自己的文件。</summary>
public static class Interchange
{
    public const int MaxFileSize = 4 << 20;

    /// <summary>导出的文件会给人看，不把中文等文字写成 \uXXXX。</summary>
    static readonly StoreJson s_readable = new(new JsonSerializerOptions(StoreJson.Default.Options) { Encoder = ReadableJsonEncoder.Instance });

    /// <param name="filePassword">给出时整个文件加密。</param>
    public static byte[] Write(Package package, string? filePassword = null)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(package, s_readable.Package);
        return string.IsNullOrEmpty(filePassword)
            ? json
            : JsonSerializer.SerializeToUtf8Bytes(SealedPackage.Seal(json, filePassword), s_readable.SealedPackage);
    }

    /// <summary>
    /// 按扩展名识别格式。内容不对时抛 <see cref="RemoteSessionException"/>，
    /// 加密的文件缺少密码或密码不对时抛 <see cref="FilePasswordException"/>。
    /// </summary>
    public static Package Read(string fileName, byte[] content, string? filePassword = null)
    {
        if (fileName.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase))
            return new() { Library = new() { Devices = [ReadRdp(Path.GetFileNameWithoutExtension(fileName), content)] } };
        try
        {
            var package = ReadJson(fileName, content, filePassword);
            if (package.Version != 1) throw new RemoteSessionException($"{fileName} 由更新版本的 RemoteOne 导出，请先更新");
            var library = package.Library?.Checked() ?? throw new RemoteSessionException($"{fileName} 里有不完整的内容");
            return package with
            {
                Library = library with
                {
                    Devices = [.. library.Devices.Select(Restrict)],
                    Accounts = [.. library.Accounts.Select(a => a with { KeyFile = LocalPath(a.KeyFile) })],
                },
            };
        }
        catch (JsonException e) { throw new RemoteSessionException($"{fileName} 不是 RemoteOne 导出的文件", e); }
    }

    /// <summary>
    /// 麦克风、文件和本机的密钥是这台电脑的权限，要由用户自己打开。登录后的命令和代理也去掉：
    /// 别人给的文件不该让用户的账号去执行他写的命令，或让连接绕到他的服务器。
    /// </summary>
    static Device Restrict(Device d) => d with
    {
        Tint = Math.Clamp(d.Tint, 0, Device.TintCount - 1),
        System = Known(d.System),
        LastWay = d.LastWay is { } way ? Known(way) : null,
        Rdp = d.Rdp is null ? null : d.Rdp with
        {
            UseMicrophone = false, TransferFiles = false, SharedFolder = "", Sound = Known(d.Rdp.Sound), Effects = Known(d.Rdp.Effects),
            Width = IsSize(d.Rdp) ? d.Rdp.Width : 0, Height = IsSize(d.Rdp) ? d.Rdp.Height : 0, Scale = d.Rdp.Scale is >= 100 and <= 500 ? d.Rdp.Scale : 0,
        },
        Vnc = d.Vnc is null ? null : d.Vnc with { Quality = Known(d.Vnc.Quality) },
        Ssh = d.Ssh is null ? null : d.Ssh with
        {
            ForwardAgent = false, LogFolder = "", StartCommand = "", Environment = "", Proxy = ProxyKind.None, ProxyHost = "", ProxyPort = 0,
            Forwards = SafeForwards(d.Ssh.Forwards), KeepAliveSeconds = Math.Clamp(d.Ssh.KeepAliveSeconds, 0, 3600),
        },
    };

    static T Known<T>(T value) where T : struct, Enum => Enum.IsDefined(value) ? value : default;

    static bool IsSize(RdpWay p) => p is { Width: >= 200 and <= 8192, Height: >= 200 and <= 8192 };

    /// <summary>别人给的文件不能让这台电脑去读网络上的“私钥”：Windows 读网络路径时会向对方登录。</summary>
    static string LocalPath(string? path)
    {
        if (path is null) return "";
        string file = SshAgent.IsAgent(path) && path.Length > SshAgent.KeyFile.Length ? path[(SshAgent.KeyFile.Length + 1)..] : path;
        return file.TrimStart() is ['\\' or '/', '\\' or '/', ..] ? "" : path;
    }

    /// <summary>转发到本机的那种会让服务器访问这台电脑的网络，和文件权限一样要由用户自己打开。</summary>
    static List<PortForward> SafeForwards(List<PortForward>? forwards) =>
        [.. (forwards ?? []).Where(f => f is { IsValid: true, Kind: not PortForwardKind.Remote })];

    static Package ReadJson(string fileName, byte[] content, string? filePassword)
    {
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
        if (root.TryGetProperty(nameof(SealedPackage.SealedVersion), out _))
        {
            if (string.IsNullOrEmpty(filePassword)) throw new FilePasswordException(fileName, isWrong: false);
            byte[] json = root.Deserialize(StoreJson.Default.SealedPackage)!.Open(filePassword) ?? throw new FilePasswordException(fileName, isWrong: true);
            return JsonSerializer.Deserialize(json, StoreJson.Default.Package)!;
        }
        if (!root.TryGetProperty(nameof(Package.Library), out _)) throw new JsonException();
        return root.Deserialize(StoreJson.Default.Package)!;
    }

    // ---------------------------------------------------------------- 系统的 SSH 配置（~/.ssh/config）

    /// <summary>把选中的电脑变成设备。登录方式相同的合用一个账户，跳板机没有选中也一起带上，不然用不了。</summary>
    public static Library FromSshConfig(IEnumerable<SshConfigHost> hosts)
    {
        var library = new Library();
        foreach (var host in hosts) Add(host);
        return library;

        Guid Add(SshConfigHost host)
        {
            Guid? via = host.Jump is null ? null : Add(host.Jump);
            if (library.Devices.Find(d => d.Address == host.Host && d.Ssh!.Port == host.Port && d.ViaId == via && library.UsernameOf(d, Way.Shell) == host.Username) is { } known) return known.Id;
            Account? account = null;
            if (host.KeyFile.Length > 0)
            {
                account = library.Accounts.Find(a => a.Username == host.Username && a.KeyFile == host.KeyFile)
                    ?? new() { Name = $"{host.Username} · {(SshAgent.IsAgent(host.KeyFile) ? SshAgent.KeyFile : Path.GetFileName(host.KeyFile))}", Username = host.Username, KeyFile = host.KeyFile };
                library = library.Put(account);
            }
            var device = new Device
            {
                Name = host.Name == host.Host ? "" : host.Name, Address = host.Host, AccountId = account?.Id, ViaId = via, Tint = library.Devices.Count % Device.TintCount,
                Ssh = new() { Port = host.Port, Username = account is null ? host.Username : "", Forwards = [.. host.Forwards], ForwardAgent = host.ForwardAgent },
            };
            library = library.Put(device);
            return device.Id;
        }
    }

    // ---------------------------------------------------------------- .rdp

    /// <summary>给其他客户端使用，不含密码。</summary>
    public static byte[] ToRdp(Device device, RdpWay p, Account? account)
    {
        string host = device.Address.Contains(':') ? $"[{device.Address}]" : device.Address;
        bool fixedSize = p.Width > 0 && p.Height > 0;
        List<string> lines =
        [
            $"full address:s:{host}:{p.Port}",
            $"username:s:{account?.Username ?? p.Username}",
            $"domain:s:{account?.Domain ?? p.Domain}",
            $"redirectclipboard:i:{(p.SyncClipboard ? 1 : 0)}",
            $"audiomode:i:{(int)p.Sound}", // 和微软的编号一样：本机、远端、不播放
            $"audiocapturemode:i:{(p.UseMicrophone ? 1 : 0)}",
            $"dynamic resolution:i:{(fixedSize ? 0 : 1)}",
        ];
        if (p.Scale > 0) lines.Add($"desktopscalefactor:i:{p.Scale}");
        if (fixedSize) lines.AddRange([$"desktopwidth:i:{p.Width}", $"desktopheight:i:{p.Height}"]);
        return [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(string.Join("\r\n", lines) + "\r\n")];
    }

    static Device ReadRdp(string name, byte[] content)
    {
        using var reader = new StreamReader(new MemoryStream(content), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
            if (line.Split(':', 3) is [var key, _, var value]) values[key.Trim()] = value.Trim();

        int port = Number("server port", Device.DefaultPort(Way.Rdp));
        string host = Text("full address");
        if (host.StartsWith('[') && host.IndexOf(']') is > 0 and var end)
        {
            if (host.AsSpan(end + 1) is [':', .. var tail] && int.TryParse(tail, out int p)) port = p;
            host = host[1..end];
        }
        else if (host.Split(':') is [var left, var right] && int.TryParse(right, out int p)) (host, port) = (left, p);
        if (host.Length == 0 || port is < 1 or > 65535) throw new RemoteSessionException($"{name}.rdp 里没有有效的电脑地址");

        string username = Text("username"), domain = Text("domain");
        if (username.Split('\\') is [{ Length: > 0 } prefix, { Length: > 0 } account]) (domain, username) = (prefix, account);
        int width = Number("desktopwidth", 0), height = Number("desktopheight", 0);
        // 微软客户端总会写尺寸；只有关掉动态调整时才当作固定尺寸
        bool fixedSize = values.ContainsKey("dynamic resolution") && Number("dynamic resolution", 1) == 0
            && width is >= 200 and <= 8192 && height is >= 200 and <= 8192;
        return new Device
        {
            Name = name.Equals(host, StringComparison.OrdinalIgnoreCase) ? "" : name,
            Address = host,
            System = SystemKind.Windows,
            Rdp = new()
            {
                Port = port,
                Username = username,
                Domain = domain,
                SyncClipboard = Number("redirectclipboard", 1) != 0,
                Sound = Number("audiomode", 0) switch { 0 => SoundPlace.Here, 1 => SoundPlace.There, _ => SoundPlace.Off },
                // 麦克风是隐私权限，不因为打开别人给的文件就启用
                Width = fixedSize ? width : 0,
                Height = fixedSize ? height : 0,
            },
        };

        string Text(string key) => values.GetValueOrDefault(key, "");
        int Number(string key, int fallback) => int.TryParse(Text(key), out int value) ? value : fallback;
    }
}
