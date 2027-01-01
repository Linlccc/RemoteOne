using System.Text;
using System.Text.RegularExpressions;

namespace RemoteOne.Core.Ssh;

/// <summary>从 SSH 配置里读出的一台电脑。</summary>
/// <param name="KeyFile">密钥文件的位置，或 <see cref="SshAgent.KeyFile"/>；空表示配置里没有说。</param>
/// <param name="Jump">先登录这台，再由它去连。</param>
/// <param name="Notes">没能照搬的设置，给用户看。</param>
public sealed record SshConfigHost(
    string Name, string Host, int Port, string Username, string KeyFile, SshConfigHost? Jump, IReadOnlyList<PortForward> Forwards, bool ForwardAgent, IReadOnlyList<string> Notes);

/// <summary>
/// 系统 SSH 程序的配置文件（~/.ssh/config），规则见 ssh_config(5)：按顺序读，每项设置以最先出现的为准。
/// 只读取，不修改，也不执行里面的命令。
/// </summary>
public sealed class SshConfig
{
    const int MaxDepth = 16, MaxJumps = 8;

    /// <param name="Conditions">全部符合才生效：外层的 Host 里可以用 Include 引入另一个文件。</param>
    sealed record Setting(IReadOnlyList<Func<Query, bool>> Conditions, string Key, string[] Values);

    /// <param name="Name">命令行里写的名字；<paramref name="Host"/> 是到目前为止得出的真实地址。</param>
    sealed record Query(string Name, string Host, string User);

    readonly string _directory;
    readonly List<Setting> _settings = [];
    readonly List<string> _names = [];
    bool _skippedMatch;

    SshConfig(string directory) => _directory = directory;

    /// <summary>配置里写明了名字的电脑，按出现的顺序。只有通配符的那些是共同的设置，不算一台电脑。</summary>
    /// <param name="directory">配置所在的文件夹，通常是 ~/.ssh。</param>
    /// <param name="agentHasKeys">没有指定密钥时，系统的 ssh-agent 能不能用。</param>
    public static List<SshConfigHost> Read(string directory, bool agentHasKeys)
    {
        var config = new SshConfig(directory);
        try { config.Load(PathIn(directory), [], 0); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RemoteSessionException("读不到 SSH 配置：" + e.Message, e); }
        return [.. config._names.Select(name => config.Find(name, "", 0, agentHasKeys, []))];
    }

    public static string PathIn(string directory) => Path.Combine(directory, "config");

    // ---------------------------------------------------------------- 读文件

    void Load(string path, IReadOnlyList<Func<Query, bool>> outer, int depth)
    {
        IReadOnlyList<Func<Query, bool>> conditions = outer;
        foreach (string line in File.ReadAllLines(path))
        {
            if (Split(line) is not [var key, .. var values] || values.Length == 0) continue;
            switch (key.ToLowerInvariant())
            {
                case "host":
                    conditions = [.. outer, q => Matches(values, q.Name)];
                    foreach (string name in values)
                        if (name.IndexOfAny(['*', '?', '!']) < 0 && !_names.Contains(name)) _names.Add(name);
                    break;
                case "match":
                    conditions = [.. outer, ReadMatch(values)];
                    break;
                case "include" when depth < MaxDepth:
                    foreach (string file in values.SelectMany(Expand)) Load(file, conditions, depth + 1);
                    break;
                default:
                    _settings.Add(new(conditions, key.ToLowerInvariant(), values));
                    break;
            }
        }
    }

    /// <summary>Include 里的相对路径从配置文件夹算起，可以用通配符；找不到的忽略，和 ssh 一样。</summary>
    IEnumerable<string> Expand(string pattern)
    {
        string path = SshKeyFile.Expand(pattern);
        if (!Path.IsPathRooted(path)) path = Path.Combine(_directory, path);
        if (path.IndexOfAny(['*', '?']) < 0) return File.Exists(path) ? [path] : [];
        string folder = Path.GetDirectoryName(path)!;
        return folder.IndexOfAny(['*', '?']) < 0 && Directory.Exists(folder)
            ? [.. Directory.EnumerateFiles(folder).Where(f => MatchesOne(Path.GetFileName(path), Path.GetFileName(f)) && !Path.GetFileName(f).StartsWith('.')).Order(StringComparer.Ordinal)]
            : [];
    }

    /// <summary>“关键字 值”或“关键字=值”，值可以用双引号括起来；# 开头的是注释。</summary>
    static string[] Split(string line)
    {
        List<string> words = [];
        var word = new StringBuilder();
        bool quoted = false, started = false;
        foreach (char c in line)
        {
            if (c == '"') { quoted = !quoted; started = true; continue; }
            bool separates = !quoted && (char.IsWhiteSpace(c) || (c == '=' && (words.Count == 0 || (words.Count == 1 && !started))));
            if (!separates)
            {
                if (c == '#' && !quoted && !started) break;
                word.Append(c);
                started = true;
            }
            else if (started)
            {
                words.Add(word.ToString());
                word.Clear();
                started = false;
            }
        }
        if (started) words.Add(word.ToString());
        return [.. words];
    }

    /// <summary>Match 只认名字、地址和用户名这几种条件；要执行命令或和当前网络有关的没法判断，整段跳过。</summary>
    Func<Query, bool> ReadMatch(string[] words)
    {
        List<Func<Query, bool>> all = [];
        for (int i = 0; i < words.Length; i++)
        {
            string key = words[i].ToLowerInvariant();
            bool negated = key.StartsWith('!');
            if (negated) key = key[1..];
            if (key == "all") { all.Add(_ => !negated); continue; }
            if (key is not ("host" or "originalhost" or "user" or "localuser") || ++i >= words.Length)
            {
                _skippedMatch = true;
                return _ => false;
            }
            string[] patterns = words[i].Split(',');
            all.Add(q => negated != Matches(patterns, key switch { "host" => q.Host, "originalhost" => q.Name, "user" => q.User, _ => Environment.UserName }));
        }
        return q => all.TrueForAll(condition => condition(q));
    }

    /// <summary>符合任何一个就算，但符合带 ! 的就不算。</summary>
    static bool Matches(IEnumerable<string> patterns, string text)
    {
        bool found = false;
        foreach (string pattern in patterns)
        {
            if (pattern.StartsWith('!')) { if (MatchesOne(pattern[1..], text)) return false; }
            else found |= MatchesOne(pattern, text);
        }
        return found;
    }

    static bool MatchesOne(string pattern, string text) =>
        Regex.IsMatch(text, "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // ---------------------------------------------------------------- 得出一台电脑的设置

    /// <param name="jump">不为 null 时用它代替配置里的跳板机，空表示不用跳板机。</param>
    SshConfigHost Find(string name, string user, int port, bool agentHasKeys, List<string> visited, string? jump = null)
    {
        List<string> notes = [];
        Dictionary<string, string[]> first = [];
        List<(string Key, string[] Values)> repeated = []; // 这几项可以写多次，全都有效
        foreach (var setting in _settings)
        {
            var query = new Query(name, first.GetValueOrDefault("hostname")?[0].Replace("%h", name) ?? name, user.Length > 0 ? user : first.GetValueOrDefault("user")?[0] ?? Environment.UserName);
            if (!setting.Conditions.All(condition => condition(query))) continue;
            if (setting.Key is "identityfile" or "localforward" or "remoteforward" or "dynamicforward") repeated.Add((setting.Key, setting.Values));
            // 跳板机的两种写法只有先出现的有效
            else if (!(setting.Key is "proxycommand" && first.ContainsKey("proxyjump")) && !(setting.Key is "proxyjump" && first.ContainsKey("proxycommand"))) first.TryAdd(setting.Key, setting.Values);
        }
        if (_skippedMatch) notes.Add("配置里有按条件生效的 Match，没有计入");

        string host = (first.GetValueOrDefault("hostname")?[0] ?? name).Replace("%h", name).Replace("%%", "%");
        if (user.Length == 0) user = first.GetValueOrDefault("user")?[0] ?? Environment.UserName;
        if (port == 0 && !(int.TryParse(first.GetValueOrDefault("port")?[0], out port) && port is > 0 and <= 65535)) port = 22;
        string Fill(string text) => text.Replace("%d", "~").Replace("%u", Environment.UserName).Replace("%r", user).Replace("%h", host).Replace("%n", name).Replace("%p", port.ToString()).Replace("%%", "%");

        string key = FindKey([.. repeated.Where(r => r.Key == "identityfile").Select(r => Fill(r.Values[0]))], Fill(first.GetValueOrDefault("identityagent")?[0] ?? ""), agentHasKeys, notes);
        string forwardAgent = first.GetValueOrDefault("forwardagent")?[0] ?? "no";
        bool forwards = !forwardAgent.Equals("no", StringComparison.OrdinalIgnoreCase);
        if (forwards && !forwardAgent.Equals("yes", StringComparison.OrdinalIgnoreCase)) notes.Add("代理转发改用系统的 ssh-agent");

        var ports = repeated.Where(r => r.Key != "identityfile").Select(r => ReadForward(r.Key, r.Values, notes)).OfType<PortForward>().Distinct().ToList();
        return new(name, host, port, user, key, FindJump(first, jump, [.. visited, name], agentHasKeys, notes), ports, forwards, notes);
    }

    string FindKey(List<string> files, string agent, bool agentHasKeys, List<string> notes)
    {
        string fromAgent = agent.Equals("none", StringComparison.OrdinalIgnoreCase) ? ""
            : agent.Length == 0 || agent is "SSH_AUTH_SOCK" or "$SSH_AUTH_SOCK" ? agentHasKeys ? SshAgent.KeyFile : ""
            : $"{SshAgent.KeyFile}:{agent}";
        files.RemoveAll(f => f.Equals("none", StringComparison.OrdinalIgnoreCase));
        // 写成公钥是指“用 agent 里的这一个”
        if (files.Exists(f => f.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)) && fromAgent.Length > 0) return fromAgent;
        if (files.Find(f => File.Exists(FullPath(f))) is { } found) return found;
        if (fromAgent.Length > 0) return fromAgent;
        if (files.Count > 0)
        {
            notes.Add($"找不到密钥文件 {files[0]}");
            return files[0];
        }
        // ssh 没有指定密钥时也会依次试这几个
        string? usual = new[] { "id_rsa", "id_ecdsa", "id_ed25519" }.FirstOrDefault(n => File.Exists(Path.Combine(_directory, n)));
        return usual is null ? "" : _directory == SshKeyFile.DefaultDirectory ? "~/.ssh/" + usual : Path.Combine(_directory, usual);

        static string FullPath(string path) => SshKeyFile.Expand(path);
    }

    SshConfigHost? FindJump(Dictionary<string, string[]> settings, string? chosen, List<string> visited, bool agentHasKeys, List<string> notes)
    {
        string? jump = chosen ?? settings.GetValueOrDefault("proxyjump")?[0];
        if (jump is null && settings.GetValueOrDefault("proxycommand") is { } command && !command[0].Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            jump = ReadProxyCommand(command);
            if (jump is null) notes.Add("用到了 ProxyCommand，这里不支持，可能连不上");
        }
        if (string.IsNullOrEmpty(jump) || jump.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;

        // “a,b”是先到 a，再由它到 b，最后到这台
        int comma = jump.LastIndexOf(',');
        string last = jump[(comma + 1)..].Trim(), before = comma < 0 ? "" : jump[..comma];
        if (last.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)) last = last[6..].TrimEnd('/');
        int at = last.LastIndexOf('@');
        string user = at < 0 ? "" : last[..at], name = last[(at + 1)..];
        int port = 0;
        int colon = name.LastIndexOf(':');
        if (colon > 0 && name.IndexOf(':') == colon || name.Contains("]:")) (name, port) = int.TryParse(name[(colon + 1)..], out int number) ? (name[..colon], number) : (name, 0);
        name = name.Trim('[', ']');
        // “Host *”里写了跳板机时，跳板机自己也符合，不能再经过自己
        if (name.Length == 0 || visited.Contains(name) || visited.Count > MaxJumps) return null;
        return Find(name, user, port, agentHasKeys, visited, comma < 0 ? null : before);
    }

    /// <summary>以前常用的写法“ssh -W %h:%p 跳板机”，和 ProxyJump 一样；其他命令返回 null。</summary>
    static string? ReadProxyCommand(string[] words)
    {
        if (words.Length == 1) words = Split(words[0]);
        if (words.Length == 0 || Path.GetFileNameWithoutExtension(words[0]) != "ssh") return null;
        string? host = null;
        bool connects = false;
        for (int i = 1; i < words.Length; i++)
        {
            if (words[i] == "-W" && i + 1 < words.Length && words[++i] is "%h:%p" or "[%h]:%p") connects = true;
            else if (words[i] == "-q") { }
            else if (words[i].StartsWith('-') || host is not null) return null;
            else host = words[i];
        }
        return connects ? host : null;
    }

    static PortForward? ReadForward(string key, string[] values, List<string> notes)
    {
        string listen = values[0];
        int colon = listen.LastIndexOf(':');
        string address = colon < 0 ? "" : listen[..colon].Trim('[', ']');
        _ = int.TryParse(listen[(colon + 1)..], out int listenPort);
        PortForward forward;
        if (key == "dynamicforward") forward = new(PortForwardKind.Dynamic, listenPort);
        else
        {
            string target = values.Length > 1 ? values[1] : "";
            int split = target.LastIndexOf(':');
            _ = int.TryParse(target[(split + 1)..], out int port);
            forward = new(key == "localforward" ? PortForwardKind.Local : PortForwardKind.Remote, listenPort, split < 0 ? "" : target[..split].Trim('[', ']'), port);
        }
        if (!forward.IsValid || listen.Contains('/'))
        {
            notes.Add($"端口转发“{string.Join(' ', values)}”这里不支持");
            return null;
        }
        if (address is not ("" or "localhost" or "127.0.0.1" or "::1")) notes.Add($"端口 {listenPort} 的转发改为只接受本机连接");
        return forward;
    }
}
