using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace RemoteOne.Core;

/// <summary>从随手输入的文字里认出来的地址。</summary>
/// <param name="Way">文字里说明了的进入方式，没有说明时为 null。</param>
/// <param name="Port">没有写时为 0。</param>
public sealed record QuickTarget(string Address, Way? Way, int Port, string Username)
{
    /// <summary>只有这一种方式的设备，不用再探测。</summary>
    public Device? ToDevice() => Way is not { } way ? null
        : new Device { Address = Address }.With(way, Device.NewOptions(way) with { Port = Port > 0 ? Port : Device.DefaultPort(way), Username = Username });

    /// <summary>认得出的写法：<c>ssh root@10.0.0.2 -p 2222</c>、<c>rdp://pc</c>、<c>10.0.0.3:5900</c>、<c>nas.local</c>。看不出地址时返回 null。</summary>
    public static QuickTarget? Parse(string text)
    {
        text = text.Trim();
        Way? way = null;
        int port = 0;
        if (text.StartsWith("ssh ", StringComparison.OrdinalIgnoreCase))
        {
            way = Core.Way.Shell;
            string[] words = text[4..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            int option = Array.IndexOf(words, "-p");
            if (option >= 0)
            {
                if (option + 1 >= words.Length || !TryPort(words[option + 1], out port)) return null;
                words = [.. words[..option], .. words[(option + 2)..]];
            }
            if (words.Length != 1) return null;
            text = words[0];
        }
        foreach (var (scheme, known) in new[] { ("rdp://", Core.Way.Rdp), ("vnc://", Core.Way.Vnc), ("ssh://", Core.Way.Shell), ("sftp://", Core.Way.Files) })
        {
            if (text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) (way, text) = (known, text[scheme.Length..].TrimEnd('/'));
        }

        string username = "";
        if (text.LastIndexOf('@') is >= 0 and var at) (username, text) = (text[..at], text[(at + 1)..]);
        if (username.Any(char.IsWhiteSpace) || username.Contains(':')) return null;

        string host = text;
        if (!IsIPv6(text) && text.LastIndexOf(':') is > 0 and var colon && !text.EndsWith(']'))
        {
            if (!TryPort(text[(colon + 1)..], out port)) return null;
            host = text[..colon];
        }
        host = host.Trim('[', ']');
        if (!IsHost(host)) return null;

        way ??= port switch { 22 => Core.Way.Shell, 3389 => Core.Way.Rdp, >= 5900 and < 5910 => Core.Way.Vnc, _ => null };
        return new(host, way, port, username);
    }

    static bool TryPort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    static bool IsIPv6(string text) => !text.StartsWith('[') && IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6;

    /// <summary>只有数字和点时必须是完整的 IPv4 地址，输到一半的不算。</summary>
    static bool IsHost(string host) =>
        host.Length > 0 && (host.All(c => char.IsAsciiDigit(c) || c == '.') ? host.Count(c => c == '.') == 3 && IPAddress.TryParse(host, out _)
            : IsIPv6(host) || host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') && Uri.CheckHostName(host) == UriHostNameType.Dns);
}
