using System.Text;
using System.Text.Json;

namespace RemoteOne.Core;

/// <summary>导入和导出连接：微软远程桌面的 .rdp 文件，以及 RemoteOne 自己的 JSON 列表。两种都不含密码。</summary>
public static class ConnectionFiles
{
    public const int MaxFileSize = 1 << 20;

    public static byte[] ToJson(IEnumerable<ConnectionProfile> profiles) =>
        JsonSerializer.SerializeToUtf8Bytes([.. profiles.Select(p => p with { CredentialId = null })], StoreJson.Default.ListConnectionProfile);

    /// <summary>按扩展名识别格式。内容不对时抛 <see cref="RemoteSessionException"/>。</summary>
    public static List<ConnectionProfile> Read(string fileName, byte[] content)
    {
        if (fileName.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase)) return [ReadRdp(Path.GetFileNameWithoutExtension(fileName), content)];
        try
        {
            var profiles = JsonSerializer.Deserialize(content, StoreJson.Default.ListConnectionProfile) ?? [];
            if (profiles.Any(p => p is null || string.IsNullOrWhiteSpace(p.Host) || p.Port is < 1 or > 65535 || !Enum.IsDefined(p.Protocol)))
                throw new RemoteSessionException($"{fileName} 里有不完整的连接");
            // 凭证留在原来的电脑上，这里没有；麦克风和文件要由这台电脑的用户自己打开
            return [.. profiles.Select(p => p with { CredentialId = null, UseMicrophone = false, TransferFiles = false })];
        }
        catch (JsonException e) { throw new RemoteSessionException($"{fileName} 不是 RemoteOne 导出的连接", e); }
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
            $"audiomode:i:{(p.PlayAudio ? 0 : 2)}",
            $"audiocapturemode:i:{(p.UseMicrophone ? 1 : 0)}",
            $"dynamic resolution:i:{(fixedSize ? 0 : 1)}",
        ];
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
            // 麦克风是隐私权限，不因为打开别人给的文件就启用
            DesktopWidth = fixedSize ? width : 0,
            DesktopHeight = fixedSize ? height : 0,
        };

        string Text(string key) => values.GetValueOrDefault(key, "");
        int Number(string key, int fallback) => int.TryParse(Text(key), out int value) ? value : fallback;
    }
}
