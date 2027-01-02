using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>搬进来和搬出去。</summary>
public sealed partial class Workspace
{
    /// <summary>
    /// 全部读懂才写入。已有的设备不覆盖，只补上它缺的进入方式；已有的账户不改，只补上缺的密码。
    /// 设备只按 Id 关联账户：如果按用户名匹配，别人给的文件就能让保存的密码发到他指定的地址。
    /// </summary>
    /// <returns>文件加密了而没有给密码时返回 false；密码不对时抛出 <see cref="FilePasswordException"/>。</returns>
    internal bool Import(List<(string Name, byte[] Content)> files, string? filePassword = null)
    {
        List<Package> packages;
        try { packages = [.. files.Select(f => Interchange.Read(f.Name, f.Content, filePassword))]; }
        catch (FilePasswordException) when (filePassword is null) { return false; }

        var (next, added, extended) = (Library, 0, 0);
        foreach (var package in packages)
        {
            next = next.Merge(package.Library, out int more, out int better);
            (added, extended) = (added + more, extended + better);
        }
        int accounts = next.Accounts.Count - Library.Accounts.Count;
        if (!Save(next)) return true;
        foreach (var (id, password) in packages.SelectMany(p => p.Passwords ?? []))
            if (password.Length > 0 && Library.FindAccount(id) is not null && Passwords.Get(id) is null) Passwords.Set(id, password);
        TellImported(added, extended, accounts);
        return true;
    }

    /// <summary>从系统的 SSH 配置（~/.ssh/config）里选的几台。</summary>
    internal void Import(List<SshConfigHost> chosen)
    {
        var next = Library.Merge(Interchange.FromSshConfig(chosen), out int added, out int extended);
        int accounts = next.Accounts.Count - Library.Accounts.Count;
        if (Save(next)) TellImported(added, extended, accounts);
    }

    void TellImported(int added, int extended, int accounts)
    {
        string[] parts = [added > 0 ? $"新增 {added} 台设备" : "", extended > 0 ? $"给 {extended} 台补上了新的进入方式" : "", accounts > 0 ? $"{accounts} 个账户" : ""];
        string text = string.Join("，", parts.Where(p => p.Length > 0));
        Tell(text.Length > 0 ? "搬好了" : "没有新的内容", text.Length > 0 ? text : "里面的设备这里都有了");
    }

    /// <param name="withPasswords">密码也放进去。</param>
    internal byte[] Export(bool withPasswords, string? filePassword) => Interchange.Write(new()
    {
        Library = Library,
        Passwords = withPasswords ? Library.Accounts.Select(a => (a.Id, Password: Passwords.Get(a.Id))).Where(p => p.Password is { Length: > 0 }).ToDictionary(p => p.Id, p => p.Password!) : null,
    }, filePassword);
}
