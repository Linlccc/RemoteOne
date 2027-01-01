using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace RemoteOne.Core;

/// <summary>从随手输入的文字里认出要连接的电脑，例如 <c>ssh root@10.0.0.2 -p 2222</c>、<c>rdp://pc</c>、<c>10.0.0.3:5900</c>。</summary>
public static class QuickConnect
{
    /// <summary>可能的连接方式，最可能的在前；看不出地址时为空。</summary>
    public static List<ConnectionProfile> Parse(string text)
    {
        text = text.Trim();
        RemoteProtocol? protocol = null;
        int port = 0;
        if (text.StartsWith("ssh ", StringComparison.OrdinalIgnoreCase))
        {
            protocol = RemoteProtocol.Ssh;
            string[] words = text[4..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            int option = Array.IndexOf(words, "-p");
            if (option >= 0)
            {
                if (option + 1 >= words.Length || !TryPort(words[option + 1], out port)) return [];
                words = [.. words[..option], .. words[(option + 2)..]];
            }
            if (words.Length != 1) return [];
            text = words[0];
        }
        foreach (var known in Enum.GetValues<RemoteProtocol>())
        {
            string scheme = known.ToString().ToLowerInvariant() + "://";
            if (text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) (protocol, text) = (known, text[scheme.Length..].TrimEnd('/'));
        }

        string username = "";
        if (text.LastIndexOf('@') is >= 0 and var at) (username, text) = (text[..at], text[(at + 1)..]);
        if (username.Any(char.IsWhiteSpace) || username.Contains(':')) return [];

        string host = text;
        if (!IsIPv6(text) && text.LastIndexOf(':') is > 0 and var colon && !text.EndsWith(']'))
        {
            if (!TryPort(text[(colon + 1)..], out port)) return [];
            host = text[..colon];
        }
        host = host.Trim('[', ']');
        if (!IsHost(host)) return [];

        RemoteProtocol[] choices = protocol is { } only ? [only] : port switch
        {
            22 => [RemoteProtocol.Ssh],
            3389 => [RemoteProtocol.Rdp],
            >= 5900 and < 5910 => [RemoteProtocol.Vnc],
            _ when username.Length > 0 || port > 0 => [RemoteProtocol.Ssh, RemoteProtocol.Rdp, RemoteProtocol.Vnc],
            _ => [RemoteProtocol.Rdp, RemoteProtocol.Vnc, RemoteProtocol.Ssh],
        };
        return [.. choices.Select(p => new ConnectionProfile { Protocol = p, Host = host, Port = port > 0 ? port : ConnectionProfile.DefaultPort(p), Username = username })];
    }

    static bool TryPort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    static bool IsIPv6(string text) => IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6;

    /// <summary>只有数字和点时必须是完整的 IPv4 地址，输到一半的不算。</summary>
    static bool IsHost(string host) =>
        host.Length > 0 && (host.All(c => char.IsAsciiDigit(c) || c == '.') ? host.Count(c => c == '.') == 3 && IPAddress.TryParse(host, out _)
            : IsIPv6(host) || host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') && Uri.CheckHostName(host) == UriHostNameType.Dns);
}
