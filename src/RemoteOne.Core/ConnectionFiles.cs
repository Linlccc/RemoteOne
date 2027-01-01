using System.Text;
using System.Text.Json;
using RemoteOne.Core.Ssh;

namespace RemoteOne.Core;

/// <summary>导入和导出：微软远程桌面的 .rdp 文件，以及 RemoteOne 自己的 JSON 文件。</summary>
public static class ConnectionFiles
{
    public const int MaxFileSize = 1 << 20;

    /// <summary>导出的文件会给人看，不把中文等文字写成 \uXXXX。</summary>
    static readonly StoreJson s_readable = new(new JsonSerializerOptions(StoreJson.Default.Options) { Encoder = ReadableJsonEncoder.Instance });

    /// <param name="filePassword">给出时整个文件加密。</param>
    public static byte[] ToJson(ExportPackage package, string? filePassword = null)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(package, s_readable.ExportPackage);
        return string.IsNullOrEmpty(filePassword)
            ? json
            : JsonSerializer.SerializeToUtf8Bytes(EncryptedPackage.Seal(json, filePassword), s_readable.EncryptedPackage);
    }

    /// <summary>
    /// 按扩展名识别格式。内容不对时抛 <see cref="RemoteSessionException"/>，
    /// 加密的文件缺少密码或密码不对时抛 <see cref="FilePasswordException"/>。
    /// </summary>
    public static ExportPackage Read(string fileName, byte[] content, string? filePassword = null)
    {
        if (fileName.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase))
            return new() { Connections = [ReadRdp(Path.GetFileNameWithoutExtension(fileName), content)] };
        try
        {
            var package = ReadJson(fileName, content, filePassword);
            if (package.Version != 1) throw new RemoteSessionException($"{fileName} 由更新版本的 RemoteOne 导出，请先更新");
            if (package.Connections is null || package.Credentials is null || package.Credentials.Contains(null!)
                || package.Connections.Any(p => p is null || string.IsNullOrWhiteSpace(p.Host) || p.Port is < 1 or > 65535 || !Enum.IsDefined(p.Protocol)))
                throw new RemoteSessionException($"{fileName} 里有不完整的内容");
            return package with
            {
                Connections = [.. package.Connections.Select(Restrict)],
                Credentials = [.. package.Credentials.Select(c => c with { KeyFile = LocalPath(c.KeyFile) })],
            };
        }
        catch (JsonException e) { throw new RemoteSessionException($"{fileName} 不是 RemoteOne 导出的文件", e); }
    }

    /// <summary>
    /// 麦克风、文件和本机的密钥是这台电脑的权限，要由用户自己打开。登录后的命令和代理也去掉：
    /// 别人给的文件不该让用户的账号去执行他写的命令，或让连接绕到他的服务器。
    /// </summary>
    static ConnectionProfile Restrict(ConnectionProfile p) => p with
    {
        UseMicrophone = false, TransferFiles = false, ForwardAgent = false, SharedFolder = "", LogFolder = "",
        StartCommand = "", Environment = "", Proxy = ProxyKind.None, ProxyHost = "", ProxyPort = 0,
        KeyFile = LocalPath(p.KeyFile), Forwards = SafeForwards(p.Forwards),
        Quality = Enum.IsDefined(p.Quality) ? p.Quality : PictureQuality.Auto,
        DesktopScale = p.DesktopScale is >= 100 and <= 500 ? p.DesktopScale : 0,
        KeepAliveSeconds = Math.Clamp(p.KeepAliveSeconds, 0, 3600),
    };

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

    static ExportPackage ReadJson(string fileName, byte[] content, string? filePassword)
    {
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        // 早期版本直接导出连接的列表
        if (root.ValueKind == JsonValueKind.Array) return new() { Connections = root.Deserialize(StoreJson.Default.ListConnectionProfile)! };
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
        if (root.TryGetProperty(nameof(EncryptedPackage.EncryptedVersion), out _))
        {
            if (string.IsNullOrEmpty(filePassword)) throw new FilePasswordException(fileName, isWrong: false);
            byte[] json = root.Deserialize(StoreJson.Default.EncryptedPackage)!.Open(filePassword) ?? throw new FilePasswordException(fileName, isWrong: true);
            return JsonSerializer.Deserialize(json, StoreJson.Default.ExportPackage)!;
        }
        if (!root.TryGetProperty(nameof(ExportPackage.Connections), out _)) throw new JsonException();
        return root.Deserialize(StoreJson.Default.ExportPackage)!;
    }

    public static byte[] ToRdp(ConnectionProfile p)
    {
        string host = p.Host.Contains(':') ? $"[{p.Host}]" : p.Host;
        bool fixedSize = p.DesktopWidth > 0 && p.DesktopHeight > 0;
        List<string> lines =
        [
            $"full address:s:{host}:{p.Port}",
            $"username:s:{p.Username}",
            $"domain:s:{p.Domain}",
            $"redirectclipboard:i:{(p.SyncClipboard ? 1 : 0)}",
            $"audiomode:i:{(p.PlayAudio ? 0 : p.PlayAudioRemotely ? 1 : 2)}",
            $"audiocapturemode:i:{(p.UseMicrophone ? 1 : 0)}",
            $"dynamic resolution:i:{(fixedSize ? 0 : 1)}",
        ];
        if (p.DesktopScale > 0) lines.Add($"desktopscalefactor:i:{p.DesktopScale}");
        if (fixedSize) lines.AddRange([$"desktopwidth:i:{p.DesktopWidth}", $"desktopheight:i:{p.DesktopHeight}"]);
        return [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(string.Join("\r\n", lines) + "\r\n")];
    }

    static ConnectionProfile ReadRdp(string name, byte[] content)
    {
        using var reader = new StreamReader(new MemoryStream(content), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
            if (line.Split(':', 3) is [var key, _, var value]) values[key.Trim()] = value.Trim();

        int port = Number("server port", ConnectionProfile.DefaultPort(RemoteProtocol.Rdp));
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
        return new ConnectionProfile
        {
            Name = name.Equals(host, StringComparison.OrdinalIgnoreCase) ? "" : name,
            Protocol = RemoteProtocol.Rdp,
            Host = host,
            Port = port,
            Username = username,
            Domain = domain,
            SyncClipboard = Number("redirectclipboard", 1) != 0,
            PlayAudio = Number("audiomode", 0) == 0,
            PlayAudioRemotely = Number("audiomode", 0) == 1,
            // 麦克风是隐私权限，不因为打开别人给的文件就启用
            DesktopWidth = fixedSize ? width : 0,
            DesktopHeight = fixedSize ? height : 0,
        };

        string Text(string key) => values.GetValueOrDefault(key, "");
        int Number(string key, int fallback) => int.TryParse(Text(key), out int value) ? value : fallback;
    }
}
