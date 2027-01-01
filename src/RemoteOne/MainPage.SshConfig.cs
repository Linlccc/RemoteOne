using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>从系统的 SSH 配置（~/.ssh/config）导入。</summary>
public sealed partial class MainPage
{
    readonly State<List<SshConfigHost>> _configHosts = new([]);
    readonly State<HashSet<string>> _configChosen = new([]);
    readonly State<bool> _shareCredentials = new(false);

    bool HasSshConfig => File.Exists(SshConfig.PathIn(SshDirectory));

    List<SshConfigHost> ChosenHosts => [.. _configHosts.Value.Where(h => _configChosen.Value.Contains(h.Name))];

    /// <summary>用户名和密钥都相同的几台，可以合用一份凭证。</summary>
    List<(string Username, string KeyFile)> SharedLogins =>
        [.. ChosenHosts.Where(h => h.KeyFile.Length > 0).GroupBy(h => (h.Username, h.KeyFile)).Where(g => g.Count() > 1).Select(g => g.Key)];

    async void OpenSshConfig()
    {
        try
        {
            string directory = SshDirectory;
            var hosts = await Task.Run(() => SshConfig.Read(directory, SshAgent.HasKeys())); // 问 ssh-agent 可能要等
            if (hosts.Count == 0) { (_error.Value, _message.Value) = ("", "SSH 配置里没有写明名字的电脑"); return; }
            (_error.Value, _message.Value) = ("", "");
            _configHosts.Value = hosts;
            _configChosen.Value = [.. hosts.Where(h => !IsInList(h)).Select(h => h.Name)];
            _shareCredentials.Value = false;
            OpenTransfer(Transfer.SshConfig);
        }
        catch (Exception e) { (_error.Value, _message.Value) = (e is RemoteSessionException ? e.Message : "读取 SSH 配置失败：" + e.Message, ""); } // async void：不能让程序退出
    }

    string UsernameOf(ConnectionProfile p) => _credentials.Value.Find(c => c.Id == p.CredentialId)?.Username ?? p.Username;

    bool IsSameHost(ConnectionProfile p, SshConfigHost h) =>
        p.Protocol == RemoteProtocol.Ssh && p.Port == h.Port && p.Host.Equals(h.Host, StringComparison.OrdinalIgnoreCase) && UsernameOf(p) == h.Username;

    bool IsInList(SshConfigHost host) => _profiles.Value.Exists(p => IsSameHost(p, host));

    void ChooseHost(SshConfigHost host, bool on) =>
        _configChosen.Value = on ? [.. _configChosen.Value, host.Name] : [.. _configChosen.Value.Where(n => n != host.Name)];

    void ChooseAllHosts() => _configChosen.Value = _configChosen.Value.Count == _configHosts.Value.Count ? [] : [.. _configHosts.Value.Select(h => h.Name)];

    static string DescribeHost(SshConfigHost h)
    {
        List<string> parts =
        [
            $"{h.Username}@{h.Host}" + (h.Port == 22 ? "" : $":{h.Port}"),
            h.KeyFile.Length == 0 ? "连接时填写密码" : SshAgent.IsAgent(h.KeyFile) ? "ssh-agent" : h.KeyFile,
        ];
        if (h.Jump is not null) parts.Add("经 " + h.Jump.Name);
        if (h.Forwards.Count > 0) parts.Add($"{h.Forwards.Count} 条端口转发");
        if (h.ForwardAgent) parts.Add("代理转发");
        return string.Join(" · ", parts);
    }

    void ImportSshConfig()
    {
        var chosen = ChosenHosts;
        if (chosen.Count == 0) { _transferError.Value = "请至少选择一台"; return; }
        List<ConnectionProfile> next = [.. _profiles.Value];
        int added = 0, skipped = 0, credentials = 0;
        try
        {
            Dictionary<(string, string), Guid> shared = [];
            foreach (var login in _shareCredentials.Value ? SharedLogins : [])
            {
                if (_vault.Items.Find(c => c.Username == login.Username && c.KeyFile == login.KeyFile) is not { } credential)
                {
                    credential = new() { Name = $"{login.Username} · {(SshAgent.IsAgent(login.KeyFile) ? SshAgent.KeyFile : Path.GetFileName(login.KeyFile))}", Username = login.Username, KeyFile = login.KeyFile };
                    _vault.Save(credential, null);
                    credentials++;
                }
                shared[login] = credential.Id;
            }
            _credentials.Value = _vault.Items;
            foreach (var host in chosen) Add(host);

            Guid Add(SshConfigHost host)
            {
                Guid? jump = host.Jump is null ? null : Add(host.Jump); // 跳板机没有勾选也要一起加上，不然用不了
                if (next.Find(p => IsSameHost(p, host) && p.JumpId == jump) is { } known)
                {
                    if (_profiles.Value.Contains(known) && chosen.Contains(host)) skipped++;
                    return known.Id;
                }
                Guid? credential = shared.TryGetValue((host.Username, host.KeyFile), out var id) ? id : null;
                var profile = new ConnectionProfile
                {
                    Name = host.Name == host.Host ? "" : host.Name, Protocol = RemoteProtocol.Ssh, Host = host.Host, Port = host.Port, Username = host.Username,
                    KeyFile = credential is null ? host.KeyFile : "", CredentialId = credential, JumpId = jump, Forwards = [.. host.Forwards], ForwardAgent = host.ForwardAgent,
                };
                next.Add(profile);
                added++;
                return profile.Id;
            }
        }
        catch (Exception e) { _transferError.Value = "导入失败：" + e.Message; return; }
        if (added > 0 && !Store(next)) { _transferError.Value = _error.Value; return; }
        CloseTransfer();
        (_error.Value, _message.Value) = ("", $"从 SSH 配置导入了 {added} 个连接" + (credentials > 0 ? $"、{credentials} 份凭证" : "") + (skipped > 0 ? $"，跳过 {skipped} 个已有的连接" : ""));
    }
}
