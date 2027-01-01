using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>把别处的连接和凭证并进来。</summary>
public sealed partial class Workspace
{
    /// <summary>
    /// 全部读懂才写入。本机已有的不覆盖，只补上缺的凭证和密码。
    /// 连接只按 Id 关联凭证：如果按用户名匹配，别人给的文件就能让保存的密码发到他指定的地址。
    /// </summary>
    /// <returns>文件加密了而没有给密码时返回 false；密码不对时抛出 <see cref="FilePasswordException"/>。</returns>
    internal bool Import(List<(string Name, byte[] Content)> files, string? filePassword = null)
    {
        List<ExportPackage> packages;
        try { packages = [.. files.Select(f => ConnectionFiles.Read(f.Name, f.Content, filePassword))]; }
        catch (FilePasswordException) when (filePassword is null) { return false; }

        int newCredentials = 0;
        foreach (var package in packages)
            foreach (var credential in package.Credentials)
            {
                string? password = package.Passwords?.GetValueOrDefault(credential.Id);
                if (Vault.Items.Find(c => c.Id == credential.Id) is not { } known)
                {
                    Vault.Save(credential, password);
                    newCredentials++;
                }
                else if (password is not null && Vault.GetPassword(known.Id) is null) Vault.Save(known, password);
            }
        _credentials.Value = Vault.Items;

        List<ConnectionProfile> next = [.. Profiles];
        int added = 0, linked = 0, skipped = 0;
        Dictionary<Guid, Guid> ids = []; // 文件里的连接最后对应到列表里的哪一条
        HashSet<Guid> isNew = [];
        List<ConnectionProfile> items = [.. packages.SelectMany(p => p.Connections)];
        HashSet<ConnectionProfile> visited = new(ReferenceEqualityComparer.Instance);
        foreach (var item in items) Add(item);

        void Add(ConnectionProfile item)
        {
            if (!visited.Add(item)) return;
            // 同一个地址经不同的 SSH 服务器是不同的电脑，所以先确定跳板机对应到哪一条，再看是不是已有的。它只在同一个文件里找，不会因为碰巧相同就用上本机的其他连接
            if (items.Find(p => p.Id == item.JumpId) is { } jump) Add(jump);
            var profile = item with { JumpId = Linked(item.JumpId), CredentialId = _credentials.Value.Exists(c => c.Id == item.CredentialId) ? item.CredentialId : null };
            int same = next.FindIndex(p => IsSameTarget(p, profile));
            if (same < 0)
            {
                next.Add(next.Exists(p => p.Id == profile.Id) ? profile with { Id = Guid.NewGuid() } : profile);
                ids[item.Id] = next[^1].Id;
                isNew.Add(next[^1].Id);
                added++;
                return;
            }
            ids[item.Id] = next[same].Id;
            if (next[same].CredentialId is null && profile.CredentialId is not null)
            {
                next[same] = next[same] with { CredentialId = profile.CredentialId };
                linked++;
            }
            else skipped++;
        }
        // 传文件用的连接也只在同一个文件里找
        next = [.. next.Select(p => isNew.Contains(p.Id) ? p with { FilesId = Linked(p.FilesId) } : p)];
        Guid? Linked(Guid? old) => old is { } known && ids.TryGetValue(known, out var id) ? id : null;
        if (added + linked > 0 && !Store(next)) return true;
        Tell($"导入了 {added} 个连接" + (newCredentials > 0 ? $"、{newCredentials} 份凭证" : "")
            + (linked > 0 ? $"，给 {linked} 个已有的连接关联了凭证" : "")
            + (skipped > 0 ? $"，跳过 {skipped} 个已有的连接" : ""));
        return true;
    }

    // ---------------------------------------------------------------- 系统的 SSH 配置（~/.ssh/config）

    bool IsSameHost(ConnectionProfile p, SshConfigHost h) =>
        p.Protocol == RemoteProtocol.Ssh && p.Port == h.Port && p.Host.Equals(h.Host, StringComparison.OrdinalIgnoreCase) && UsernameOf(p) == h.Username;

    internal bool Has(SshConfigHost host) => Profiles.Exists(p => IsSameHost(p, host));

    /// <summary>用户名和密钥都相同的几台，可以合用一份凭证。</summary>
    internal static List<(string Username, string KeyFile)> SharedLogins(IEnumerable<SshConfigHost> hosts) =>
        [.. hosts.Where(h => h.KeyFile.Length > 0).GroupBy(h => (h.Username, h.KeyFile)).Where(g => g.Count() > 1).Select(g => g.Key)];

    /// <param name="shares">登录方式相同的合用一份凭证。</param>
    /// <returns>没有成功时是原因，否则为空。</returns>
    internal string Import(List<SshConfigHost> chosen, bool shares)
    {
        List<ConnectionProfile> next = [.. Profiles];
        int added = 0, skipped = 0, credentials = 0;
        try
        {
            Dictionary<(string, string), Guid> shared = [];
            foreach (var login in shares ? SharedLogins(chosen) : [])
            {
                if (Vault.Items.Find(c => c.Username == login.Username && c.KeyFile == login.KeyFile) is not { } credential)
                {
                    credential = new() { Name = $"{login.Username} · {(SshAgent.IsAgent(login.KeyFile) ? SshAgent.KeyFile : Path.GetFileName(login.KeyFile))}", Username = login.Username, KeyFile = login.KeyFile };
                    Vault.Save(credential, null);
                    credentials++;
                }
                shared[login] = credential.Id;
            }
            _credentials.Value = Vault.Items;
            foreach (var host in chosen) Add(host);

            Guid Add(SshConfigHost host)
            {
                Guid? jump = host.Jump is null ? null : Add(host.Jump); // 跳板机没有勾选也要一起加上，不然用不了
                if (next.Find(p => IsSameHost(p, host) && p.JumpId == jump) is { } known)
                {
                    if (Profiles.Contains(known) && chosen.Contains(host)) skipped++;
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
        catch (Exception e) { return "导入失败：" + e.Message; }
        if (added > 0 && !Store(next)) return Notice?.Text ?? "";
        Tell($"从 SSH 配置导入了 {added} 个连接" + (credentials > 0 ? $"、{credentials} 份凭证" : "") + (skipped > 0 ? $"，跳过 {skipped} 个已有的连接" : ""));
        return "";
    }
}
