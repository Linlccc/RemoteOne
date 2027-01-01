using System.Text.Json;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>还缺什么，决定接下来打开哪个窗口让用户补上。</summary>
public enum Missing { Settings, Password, Passphrase }

/// <summary>现在还不能连接，<see cref="Exception.Message"/> 给用户看。</summary>
internal sealed class NotReadyException(string message, Missing missing) : Exception(message)
{
    public Missing Missing => missing;
}

/// <summary>连接时要交出去的登录信息。</summary>
internal sealed record Login(ConnectionProfile Profile, Credentials Credentials, SshTarget? Jump);

/// <summary>给用户看一会儿的提示。</summary>
internal sealed record Notice(string Text, bool IsError = false, string Action = "", Action? Run = null);

/// <summary>所有窗口共用的一份数据：连接、凭证、信任过的证书、设置，以及打开着的窗口。只在界面线程上使用。</summary>
public sealed partial class Workspace
{
    public const int DefaultFontSize = 14, MinFontSize = 8, MaxFontSize = 40;

    readonly ProfileStore _profileStore;
    readonly ViewSettingsStore _settingsStore;
    readonly State<List<ConnectionProfile>> _profiles = new([]);
    readonly State<List<SavedCredential>> _credentials = new([]);
    readonly State<ViewSettings> _settings = new(new());
    readonly State<Notice?> _notice = new(null);

    /// <param name="sshDirectory">在这里找 SSH 配置和可以直接选用的密钥。</param>
    public Workspace(string directory, string sshDirectory)
    {
        (Directory, SshDirectory) = (directory, sshDirectory);
        _profileStore = new(Path.Combine(directory, "connections.json"));
        _settingsStore = new(Path.Combine(directory, "view.json"));
        Trust = new(Path.Combine(directory, "trusted-certificates.json"));
        Vault = new(directory);
        _settings.Value = _settingsStore.Load();
        try
        {
            Vault.Load();
            _credentials.Value = Vault.Items;
            _profiles.Value = _profileStore.Load();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Warn("读取保存的连接和凭证失败：" + e.Message);
        }
    }

    public string Directory { get; }
    public string SshDirectory { get; }
    internal CertificateTrustStore Trust { get; }
    internal CredentialVault Vault { get; }

    /// <summary>主窗口在第一个。</summary>
    internal State<List<Shell>> Windows { get; } = new([]);
    internal Shell Main => Windows.Value[0];
    internal IEnumerable<SessionTab> Tabs => Windows.Value.SelectMany(w => w.Tabs);

    // ---------------------------------------------------------------- 提示

    internal Notice? Notice => _notice.Value;

    internal void Tell(string text, string action = "", Action? run = null) => _notice.Value = new(text, Action: action, Run: run);
    internal void Warn(string text) => _notice.Value = new(text, IsError: true);
    internal void DismissNotice(Notice? notice)
    {
        if (ReferenceEquals(_notice.Value, notice)) _notice.Value = null;
    }

    // ---------------------------------------------------------------- 设置

    public ViewSettings Settings => _settings.Value;

    public void Change(Func<ViewSettings, ViewSettings> change)
    {
        _settings.Value = change(_settings.Value);
        _settingsStore.Save(_settings.Value);
    }

    public int FontSize => Settings.TerminalFontSize > 0 ? Math.Clamp(Settings.TerminalFontSize, MinFontSize, MaxFontSize) : DefaultFontSize;

    public void SetFontSize(int size) => Change(s => s with { TerminalFontSize = Math.Clamp(size, MinFontSize, MaxFontSize) });

    public void SetLook(Func<TerminalLook, TerminalLook> change) => Change(s => s with { Terminal = change(s.Terminal) });

    // ---------------------------------------------------------------- 连接

    public List<ConnectionProfile> Profiles => _profiles.Value;

    /// <summary>已有的分组名，忽略大小写合并。</summary>
    public List<string> Groups =>
        [.. Profiles.Select(p => p.Group).Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>写不进去时提示原因，列表保持原样。</summary>
    internal bool Store(List<ConnectionProfile> next)
    {
        try
        {
            _profileStore.Save(next);
            _profiles.Value = next;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Warn("保存失败：" + e.Message);
            return false;
        }
    }

    internal bool Store(ConnectionProfile profile)
    {
        List<ConnectionProfile> next = [.. Profiles];
        int index = next.FindIndex(p => p.Id == profile.Id);
        if (index >= 0) next[index] = profile;
        else next.Add(profile);
        return Store(next);
    }

    /// <summary>直接删除，几秒内可以撤销。</summary>
    internal void Delete(IReadOnlyCollection<Guid> ids)
    {
        var before = Profiles;
        List<ConnectionProfile> removed = [.. before.Where(p => ids.Contains(p.Id))];
        if (removed.Count == 0 || !Store([.. before.Where(p => !ids.Contains(p.Id))])) return;
        Tell(removed.Count == 1 ? $"已删除“{removed[0].DisplayName}”" : $"已删除 {removed.Count} 台电脑", "撤销", () =>
        {
            List<ConnectionProfile> next = [.. Profiles]; // 这几秒里可能又加了别的
            foreach (var profile in removed) next.Insert(Math.Min(before.IndexOf(profile), next.Count), profile);
            Store(next);
        });
    }

    internal static string AddressOf(ConnectionProfile p) =>
        p.Port == ConnectionProfile.DefaultPort(p.Protocol) ? p.Host : p.Host.Contains(':') ? $"[{p.Host}]:{p.Port}" : $"{p.Host}:{p.Port}";

    internal string UsernameOf(ConnectionProfile p) => CredentialOf(p)?.Username ?? p.Username;

    internal static bool IsSameTarget(ConnectionProfile a, ConnectionProfile b) =>
        a.Protocol == b.Protocol && a.Port == b.Port && a.Username == b.Username && a.Domain == b.Domain && a.JumpId == b.JumpId
        && a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase);

    /// <summary>空格隔开的每个词都要出现在名称、地址、用户名或分组里。</summary>
    internal List<ConnectionProfile> Search(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } words
            ? [.. Profiles.Where(p => words.All(w => new[] { p.Name, p.Host, UsernameOf(p), p.Group }.Any(t => t.Contains(w, StringComparison.CurrentCultureIgnoreCase))))]
            : Profiles;

    /// <summary>输入的内容像地址、又不是已经保存的电脑时，可以直接连接。</summary>
    internal List<ConnectionProfile> Quick(string text)
    {
        bool looksLikeAddress = text.AsSpan().IndexOfAny(".:@") >= 0 || text.StartsWith("ssh ", StringComparison.OrdinalIgnoreCase);
        if (!looksLikeAddress && Search(text).Count > 0) return [];
        return [.. QuickConnect.Parse(text).Where(q => !Profiles.Exists(p => p.Protocol == q.Protocol && p.Port == q.Port && p.Host.Equals(q.Host, StringComparison.OrdinalIgnoreCase)
            && (q.Username.Length == 0 || UsernameOf(p) == q.Username)))];
    }

    // ---------------------------------------------------------------- 凭证

    public List<SavedCredential> Credentials => _credentials.Value;

    internal SavedCredential? CredentialOf(ConnectionProfile profile) => Credentials.Find(c => c.Id == profile.CredentialId);

    internal int UseCount(Guid? id) => Profiles.Count(p => p.CredentialId is not null && p.CredentialId == id);

    /// <param name="password">null 表示不改动已保存的密码。</param>
    internal void Save(SavedCredential credential, string? password)
    {
        Vault.Save(credential, password);
        _credentials.Value = Vault.Items;
    }

    /// <summary>用它的连接改为每次询问密码。</summary>
    internal void DeleteCredential(Guid id)
    {
        Vault.Delete(id);
        _credentials.Value = Vault.Items;
        if (UseCount(id) > 0) Store([.. Profiles.Select(p => p.CredentialId == id ? p with { CredentialId = null } : p)]);
    }

    /// <summary>可以直接选用的密钥，包括 ssh-agent。</summary>
    internal List<string> FindKeys() => [.. SshKeyFile.Find(SshDirectory), .. SshAgent.IsAvailable ? [SshAgent.KeyFile] : Array.Empty<string>()];

    // ---------------------------------------------------------------- 登录

    /// <summary>还没有保存登录方式、需要先问的。用密钥时一般不用填什么，需要口令再问。</summary>
    internal static bool AsksFirst(ConnectionProfile profile) => profile.CredentialId is null && profile.Protocol switch
    {
        RemoteProtocol.Rdp => true,
        RemoteProtocol.Vnc => profile.Username.Length > 0,
        _ => profile.KeyFile.Length == 0,
    };

    /// <summary>把账户和密码存成新凭证，并让连接使用它。</summary>
    internal ConnectionProfile Remember(ConnectionProfile profile, string password)
    {
        var credential = new SavedCredential
        {
            Name = profile.Username.Length > 0 ? $"{profile.Username}@{profile.Host}" : profile.Host,
            Username = profile.Username, Domain = profile.Domain, KeyFile = profile.KeyFile,
        };
        Save(credential, password.Length > 0 ? password : null);
        return profile with { CredentialId = credential.Id, KeyFile = "" };
    }

    /// <summary>备齐登录要用的东西，并把这条连接记到列表里。缺什么时抛出 <see cref="NotReadyException"/>。</summary>
    /// <param name="typed">用户刚填写的密码或口令；没有问过时为 null。</param>
    /// <param name="remember">把用户名和密码存成凭证。</param>
    internal Login Prepare(ConnectionProfile profile, string? typed, bool remember)
    {
        try
        {
            var credential = CredentialOf(profile);
            if (profile.CredentialId is not null && credential is null) profile = profile with { CredentialId = null };
            if (credential is not null) profile = profile with { Username = credential.Username, Domain = profile.Protocol == RemoteProtocol.Rdp ? credential.Domain : "", KeyFile = "" };
            string keyFile = credential?.KeyFile ?? profile.KeyFile, password = typed ?? "";
            bool isRdp = profile.Protocol == RemoteProtocol.Rdp, isSsh = profile.Protocol == RemoteProtocol.Ssh;
            if (keyFile.Length > 0 && !isSsh)
                throw new NotReadyException($"凭证“{credential!.DisplayName}”用的是 SSH 密钥，不能用来登录 {profile.Protocol.ToString().ToUpperInvariant()}", Missing.Settings);
            if (credential is not null && typed is null)
            {
                if (Vault.GetPassword(credential.Id) is { } saved && (saved.Length > 0 || !isRdp)) password = saved;
                else if (keyFile.Length == 0) throw new NotReadyException($"没有读到“{credential.DisplayName}”的密码，请填写", Missing.Password);
            }
            if (profile.Username.Length == 0 && (isRdp || isSsh))
                throw credential is null ? new NotReadyException("请填写用户名", Missing.Password) : new($"凭证“{credential.DisplayName}”里没有用户名，请先补上", Missing.Settings);
            if (password.Length == 0 && (isRdp || isSsh && keyFile.Length == 0))
                throw new NotReadyException(isSsh && credential is null ? "请填写密码，或者改用密钥文件" : "请填写密码", Missing.Password);
            if (isSsh && NeedsPassphrase(keyFile, password)) throw new NotReadyException("这个密钥需要口令", Missing.Passphrase);

            var jump = ResolveJump(profile);
            if (credential is not null && typed is not null) Save(credential, password);
            if (credential is null && remember) profile = Remember(profile, password);

            // 连接过的都留在列表里；同一台电脑和账户不重复添加
            if (!Profiles.Exists(p => p.Id == profile.Id) && Profiles.Find(p => IsSameTarget(p, profile)) is { } known)
                profile = profile with
                {
                    Id = known.Id, IsFavorite = known.IsFavorite,
                    Name = profile.Name.Length > 0 ? profile.Name : known.Name, Group = profile.Group.Length > 0 ? profile.Group : known.Group,
                };
            Store(profile);
            return new(profile, new Credentials(profile.Username, password, profile.Domain, keyFile), jump);
        }
        catch (RemoteSessionException e) { throw new NotReadyException(e.Message, Missing.Settings); } // 密钥文件或跳板机有问题
        catch (Exception e) when (e is not NotReadyException) { throw new NotReadyException("读写凭证失败：" + e.Message, Missing.Password); }
    }

    SshTarget? ResolveJump(ConnectionProfile profile, params Guid[] visited) =>
        profile.JumpId is { } id ? ResolveLink(id, profile.Protocol == RemoteProtocol.Ssh ? "跳板机" : "SSH 连接", [.. visited, profile.Id]) : null;

    /// <summary>关联的连接用它自己保存的登录方式，连接时没有机会再问，缺什么要先说清楚。</summary>
    internal SshTarget ResolveLink(Guid id, string role, params Guid[] visited)
    {
        if (visited.Contains(id)) throw new RemoteSessionException("跳板机的设置绕了一圈又回到自己，请修改其中一条");
        var link = Profiles.Find(p => p.Id == id && p.Protocol == RemoteProtocol.Ssh)
            ?? throw new RemoteSessionException($"选用的{role}已经从列表里删除，请重新选择");
        var credential = CredentialOf(link);
        string username = credential?.Username ?? link.Username, keyFile = credential?.KeyFile ?? link.KeyFile;
        string password = (credential is null ? null : Vault.GetPassword(credential.Id)) ?? "";
        if (username.Length == 0) throw new RemoteSessionException($"{role}“{link.DisplayName}”没有填写用户名");
        if (keyFile.Length == 0 && password.Length == 0)
            throw new RemoteSessionException($"{role}“{link.DisplayName}”没有保存密码。请先给它选一份凭证，或改用密钥登录");
        if (NeedsPassphrase(keyFile, password)) throw new RemoteSessionException($"{role}“{link.DisplayName}”的密钥需要口令。请先把它存成凭证");
        return SessionTab.TargetOf(link, new(username, password, KeyFile: keyFile), ResolveJump(link, visited));
    }

    /// <summary>有口令时在后台读，解开要花点时间；没有口令时在这里先看看要不要问。</summary>
    static bool NeedsPassphrase(string keyFile, string password)
    {
        if (keyFile.Length == 0 || password.Length > 0 || SshAgent.IsAgent(keyFile)) return false;
        using var key = SshKeyFile.Open(keyFile, "");
        return key is null;
    }

    // ---------------------------------------------------------------- 已信任的证书

    List<string> TrustedEndpoints(ConnectionProfile profile)
    {
        if (profile.Protocol == RemoteProtocol.Ssh) return [CertificateTrustStore.SshEndpoint(profile.Host, profile.Port)];
        string via = Profiles.Find(p => p.Id == profile.JumpId) is { } jump ? CertificateTrustStore.Endpoint(jump.Host, jump.Port) : "";
        return [CertificateTrustStore.Endpoint(profile.Host, profile.Port, via), CertificateTrustStore.MacEndpoint(profile.Host, profile.Port, via)];
    }

    internal bool IsTrusted(ConnectionProfile profile)
    {
        try { return TrustedEndpoints(profile).Exists(e => Trust.Find(e) is not null); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    internal void Distrust(ConnectionProfile profile)
    {
        try
        {
            TrustedEndpoints(profile).ForEach(Trust.Remove);
            Tell($"已清除，下次连接会重新确认{(profile.Protocol == RemoteProtocol.Ssh ? "指纹" : "证书")}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { Warn("清除失败：" + e.Message); }
    }

    internal async void Wake(string macAddress)
    {
        try
        {
            await WakeOnLan.SendAsync(macAddress);
            Tell("已发送唤醒消息，对方开机通常要等一会儿");
        }
        catch (Exception e) { Warn(e.Message); } // async void：不能让程序退出
    }
}
