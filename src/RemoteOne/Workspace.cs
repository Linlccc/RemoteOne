using System.Text.Json;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;
using PreferencesStore = RemoteOne.Core.PreferencesStore;

namespace RemoteOne;

/// <summary>登录画面上填的内容。</summary>
/// <param name="NeedsPassphrase">只差密钥的口令。</param>
/// <param name="Error">上次为什么没有登录成功。</param>
public sealed record LoginForm(string Username = "", string Domain = "", string Password = "", string KeyFile = "", bool UsesKey = false, bool Remember = true, bool NeedsPassphrase = false, string Error = "");

/// <summary>还缺登录信息，把 <see cref="Form"/> 给用户填。</summary>
internal sealed class LoginNeededException(LoginForm form) : Exception(form.Error)
{
    public LoginForm Form => form;
}

/// <summary>连接时要交出去的东西。</summary>
/// <param name="Connected">登录成功后调用：这时才把填写的内容存下来，填错的不存。</param>
internal sealed record Login(Credentials Credentials, SshTarget? Via, Action? Connected);

/// <summary>一台设备在不在线。</summary>
/// <param name="Latency">最近一次的延迟；null 表示不在线。</param>
/// <param name="History">最近几次的延迟（毫秒），不在线的不记。</param>
public sealed record Pulse(TimeSpan? Latency, List<double> History);

/// <summary>所有窗口共用的一份数据：设备、账户、现场、偏好、信任过的证书，以及打开着的窗口。只在界面线程上使用。</summary>
public sealed partial class Workspace
{
    public const int DefaultFontSize = 14, MinFontSize = 8, MaxFontSize = 40;

    readonly LibraryStore _store;
    readonly PreferencesStore _preferencesStore;
    readonly State<Library> _library = new(new());
    readonly State<Preferences> _preferences = new(new());

    /// <param name="sshDirectory">在这里找 SSH 配置和可以直接选用的密钥。</param>
    public Workspace(string directory, string sshDirectory)
    {
        (Directory, SshDirectory) = (directory, sshDirectory);
        _store = new(Path.Combine(directory, "library.json"));
        _preferencesStore = new(Path.Combine(directory, "preferences.json"));
        Trust = new(Path.Combine(directory, "trusted-certificates.json"));
        Passwords = new(Path.Combine(directory, "passwords.json"), Path.Combine(directory, "passwords.key"));
        Pictures = new(Path.Combine(directory, "pictures"), Passwords);
        _preferences.Value = _preferencesStore.Load();
        try
        {
            if (_store.Load() is { } saved) _library.Value = saved;
            else if (OldData.Read(directory) is { } old) Save(old);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            CannotRead = true;
            Warn("读不出保存的设备", e.Message);
        }
    }

    public string Directory { get; }
    public string SshDirectory { get; }
    internal CertificateTrustStore Trust { get; }
    internal PasswordStore Passwords { get; }
    internal PictureStore Pictures { get; }

    /// <summary>保存的内容读不懂。这时不能往回写，否则会盖掉它。</summary>
    bool CannotRead { get; }

    /// <summary>主窗口在第一个。</summary>
    internal State<List<Shell>> Windows { get; } = new([]);
    internal Shell Main => Windows.Value[0];
    internal IEnumerable<LiveSession> Live => Windows.Value.SelectMany(w => w.Live);

    // ---------------------------------------------------------------- 提示

    internal ToastStore Toasts { get; } = new();

    internal void Tell(string text, string detail = "", string action = "", Action? run = null) =>
        Toasts.Show(new ToastOptions { Title = text, Description = detail.Length > 0 ? detail : null, ActionLabel = run is null ? null : action, OnAction = run, DurationMs = run is null ? 4000 : 8000 });

    internal void Warn(string text, string detail = "") =>
        Toasts.Show(new ToastOptions { Title = text, Description = detail.Length > 0 ? detail : null, Tone = ToastTone.Danger, DurationMs = 10_000 });

    // ---------------------------------------------------------------- 偏好

    public Preferences Preferences => _preferences.Value;

    public void Prefer(Func<Preferences, Preferences> change)
    {
        _preferences.Value = change(_preferences.Value);
        _preferencesStore.Save(_preferences.Value);
    }

    public void SetLook(Func<TerminalLook, TerminalLook> change) => Prefer(p => p with { Terminal = change(p.Terminal) });

    public int FontSize => Preferences.Terminal.FontSize > 0 ? Math.Clamp(Preferences.Terminal.FontSize, MinFontSize, MaxFontSize) : DefaultFontSize;

    public void SetFontSize(int size) => SetLook(l => l with { FontSize = Math.Clamp(size, MinFontSize, MaxFontSize) });

    // ---------------------------------------------------------------- 设备

    public Library Library => _library.Value;

    /// <summary>写不进去时提示原因，内容保持原样。</summary>
    internal bool Save(Library next)
    {
        if (ReferenceEquals(next, Library)) return true;
        try
        {
            if (CannotRead) throw new IOException("原来保存的内容读不出来，为了不盖掉它，这次的改动没有保存");
            _store.Save(next);
            _library.Value = next;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Warn("没有保存", e.Message);
            return false;
        }
    }

    /// <summary>只换掉界面上看到的，不写文件；拖动途中用。</summary>
    internal void Preview(Library next) => _library.Value = next;

    /// <summary>改动一台已经保存的设备；不在了就什么也不做。</summary>
    internal void Change(Guid id, Func<Device, Device> change)
    {
        if (Library.Find(id) is { } device && change(device) is var next && next != device) Save(Library.Put(next));
    }

    /// <summary>直接删除，几秒内可以撤销。画面也一起删掉。</summary>
    internal void Delete(IReadOnlyCollection<Guid> ids)
    {
        var before = Library;
        List<Device> removed = [.. before.Devices.Where(d => ids.Contains(d.Id))];
        if (removed.Count == 0) return;
        if (!Save(before with
        {
            Devices = [.. before.Devices.Where(d => !ids.Contains(d.Id))],
            Scenes = [.. before.Scenes.Where(s => s.Layout.Leaves.TrueForAll(l => !ids.Contains(l.DeviceId)))],
        })) return;
        Tell(removed.Count == 1 ? $"已删除“{removed[0].DisplayName}”" : $"已删除 {removed.Count} 台设备", "", "撤销", () =>
        {
            var now = Library; // 这几秒里可能又加了别的
            List<Device> devices = [.. now.Devices];
            foreach (var device in removed) devices.Insert(Math.Min(before.Devices.IndexOf(device), devices.Count), device);
            Save(now with { Devices = devices, Scenes = [.. now.Scenes, .. before.Scenes.Where(s => !now.Scenes.Exists(n => n.Id == s.Id))] });
        });
    }

    internal int NextTint => Library.Devices.Count == 0 ? 0 : (Library.Devices[^1].Tint + 1) % Device.TintCount;

    /// <summary>
    /// 空格隔开的每个词都要出现在名称、地址、标签、备注或用户名里。固定的在最前，其余按用户排的顺序。
    /// </summary>
    internal List<Device> Search(string text, string? tag = null)
    {
        string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return [.. Library.Devices.Where(d => (tag is null || d.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) && Array.TrueForAll(words, w => Matches(d, w)))
            .OrderByDescending(d => d.IsPinned)];

        bool Matches(Device d, string word) => new[] { d.Name, d.Address, d.Note }.Concat(d.Tags).Concat(d.Ways.Select(w => Library.UsernameOf(d, w)))
            .Any(t => t.Contains(word, StringComparison.CurrentCultureIgnoreCase));
    }

    /// <summary>输入的内容像一个还没有保存的地址时返回它。</summary>
    internal QuickTarget? Recognize(string text)
    {
        if (text.AsSpan().IndexOfAny(".:@") < 0 && !text.TrimStart().StartsWith("ssh ", StringComparison.OrdinalIgnoreCase)) return null;
        return QuickTarget.Parse(text) is { } target && !Library.Devices.Exists(d => d.Address.Equals(target.Address, StringComparison.OrdinalIgnoreCase)
            && (target.Way is not { } way || d[way] is { } known && (target.Port == 0 || known.Port == target.Port) && (target.Username.Length == 0 || Library.UsernameOf(d, way) == target.Username))) ? target : null;
    }

    // ---------------------------------------------------------------- 账户

    /// <param name="password">null 表示不改动已保存的密码。</param>
    internal void Save(Account account, string? password)
    {
        try
        {
            if (password is { Length: > 0 }) Passwords.Set(account.Id, password);
            else if (password is not null) Passwords.Remove(account.Id);
            Save(Library.Put(account));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Warn("账户没有保存", e.Message); }
    }

    internal void DeleteAccount(Guid id)
    {
        try
        {
            if (Save(Library.RemoveAccount(id))) Passwords.Remove(id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Warn("密码没有删掉", e.Message); }
    }

    /// <summary>可以直接选用的密钥，包括 ssh-agent。</summary>
    internal List<string> FindKeys() => [.. SshKeyFile.Find(SshDirectory), .. SshAgent.IsAvailable ? [SshAgent.KeyFile] : Array.Empty<string>()];

    // ---------------------------------------------------------------- 登录

    /// <summary>备齐登录要用的东西。缺什么时抛出 <see cref="LoginNeededException"/>，设置有问题时抛出 <see cref="RemoteSessionException"/>。</summary>
    /// <param name="typed">用户刚填写的；没有问过时为 null。</param>
    internal Login Prepare(Device device, Way way, LoginForm? typed)
    {
        var options = device[way] ?? throw new RemoteSessionException($"“{device.DisplayName}”已经没有“{Say.NameOf(device, way)}”这种方式");
        bool isSsh = way is Way.Shell or Way.Files;
        var account = Library.FindAccount(device.AccountFor(way));
        var form = typed ?? new LoginForm(options.Username, options.Domain);
        Action? connected = null;
        Credentials credentials;
        if (typed is not null)
        {
            string key = isSsh && typed.UsesKey ? typed.KeyFile.Trim() : "";
            credentials = new(typed.Username.Trim(), typed.Password, way == Way.Rdp ? typed.Domain.Trim() : "", key);
            connected = () => Remember(device.Id, way, credentials, typed.Remember);
        }
        else if (account is not null)
        {
            credentials = new(account.Username, Passwords.Get(account.Id) ?? "", way == Way.Rdp ? account.Domain : "", account.KeyFile);
            form = form with { Username = account.Username, Domain = account.Domain, KeyFile = account.KeyFile, UsesKey = account.KeyFile.Length > 0 };
            if (!isSsh && account.KeyFile.Length > 0) throw new LoginNeededException(new(Error: $"账户“{account.DisplayName}”用的是 SSH 密钥，登录桌面要另外填写"));
        }
        // 同一台设备上已经登录过、又没有保存的，不再问一次
        else if (Live.FirstOrDefault(s => s.Device.Id == device.Id && s.Credentials is not null && s.Way is Way.Shell or Way.Files == isSsh && s.Phase == LivePhase.Live) is { } other)
            credentials = other.Credentials!;
        // 有的 VNC 不用密码，先试一次
        else if (way == Way.Vnc && options.Username.Length == 0) credentials = new("", "");
        else throw new LoginNeededException(form);

        if (credentials.Username.Length == 0 && way != Way.Vnc) throw new LoginNeededException(form with { Error = typed is null ? "" : "请填写用户名" });
        if (isSsh && typed is { UsesKey: true } && credentials.KeyFile.Length == 0) throw new LoginNeededException(form with { Error = "请选一个密钥" });
        if (credentials.Password.Length == 0 && (way == Way.Rdp || isSsh && credentials.KeyFile.Length == 0))
            throw new LoginNeededException(form with { Error = typed is null ? "没有保存密码，请填写" : "请填写密码" });
        if (isSsh && NeedsPassphrase(credentials.KeyFile, credentials.Password)) throw new LoginNeededException(form with { NeedsPassphrase = true, Error = "这个密钥需要口令" });
        return new(credentials, ResolveVia(device), connected);
    }

    /// <summary>登录成功后，把填写的内容存成账户；用户不想保存时只记住用户名。</summary>
    void Remember(Guid id, Way way, Credentials typed, bool keeps)
    {
        if (Library.Find(id) is not { } device || device[way] is not { } options) return;
        if (!keeps)
        {
            Change(id, d => d.With(way, options with { Username = typed.Username, Domain = typed.Domain }));
            return;
        }
        var account = Library.FindAccount(device.AccountFor(way));
        bool isSame = account is not null && account.Username == typed.Username && account.KeyFile == typed.KeyFile;
        account = isSame ? account! with { Domain = typed.Domain.Length > 0 ? typed.Domain : account.Domain }
            : new() { Name = typed.Username.Length > 0 ? $"{typed.Username}@{device.DisplayName}" : device.DisplayName, Username = typed.Username, Domain = typed.Domain, KeyFile = typed.KeyFile };
        Save(account, typed.Password);
        if (isSame) return;
        // 设备还没有账户时给整台设备用；已经有了，说明这种方式的登录方式不同
        Change(id, d => d.AccountId is null ? d with { AccountId = account.Id } : d.With(way, d[way]! with { AccountId = account.Id }));
    }

    SshTarget? ResolveVia(Device device, params Guid[] visited) => device.ViaId is { } id ? ResolveLink(id, [.. visited, device.Id]) : null;

    /// <summary>被经由的设备用它自己保存的登录方式，连接时没有机会再问，缺什么要先说清楚。</summary>
    SshTarget ResolveLink(Guid id, Guid[] visited)
    {
        if (visited.Contains(id)) throw new RemoteSessionException("“经由”绕了一圈又回到自己，请修改其中一台");
        var link = Library.Find(id) is { Ssh: not null } found ? found : throw new RemoteSessionException("要经由的那台设备已经删除，或者没有开启命令行，请重新选择");
        var account = Library.FindAccount(link.AccountFor(Way.Shell));
        string password = (account is null ? null : Passwords.Get(account.Id)) ?? "";
        if (account is null || account.Username.Length == 0 || account.KeyFile.Length == 0 && password.Length == 0)
            throw new RemoteSessionException($"要经由“{link.DisplayName}”，但它还没有保存登录方式。请先打开一次它的命令行并记住登录");
        if (NeedsPassphrase(account.KeyFile, password)) throw new RemoteSessionException($"要经由“{link.DisplayName}”，但它的密钥需要口令。请先打开一次它的命令行并记住登录");
        return TargetOf(link, new(account.Username, password, KeyFile: account.KeyFile), ResolveVia(link, visited));
    }

    internal static SshTarget TargetOf(Device device, Credentials credentials, SshTarget? via)
    {
        var ssh = device.Ssh!;
        var target = new SshTarget(device.Address, ssh.Port, credentials, via)
        {
            Compress = ssh.Compress,
            Proxy = ssh.Proxy == ProxyKind.None ? null : new(ssh.Proxy, ssh.ProxyHost, ssh.ProxyPort),
        };
        return ssh.KeepAliveSeconds > 0 ? target with { KeepAlive = TimeSpan.FromSeconds(ssh.KeepAliveSeconds) } : target;
    }

    /// <summary>有口令时在后台读，解开要花点时间；没有口令时在这里先看看要不要问。</summary>
    static bool NeedsPassphrase(string keyFile, string password)
    {
        if (keyFile.Length == 0 || password.Length > 0 || SshAgent.IsAgent(keyFile)) return false;
        using var key = SshKeyFile.Open(keyFile, "");
        return key is null;
    }

    // ---------------------------------------------------------------- 已信任的证书

    List<string> TrustedEndpoints(Device device)
    {
        string via = Library.Find(device.ViaId) is { Ssh: { } ssh } link ? CertificateTrustStore.Endpoint(link.Address, ssh.Port) : "";
        List<string> result = [];
        if (device.Ssh is not null) result.Add(CertificateTrustStore.SshEndpoint(device.Address, device.Ssh.Port));
        if (device.Rdp is not null) result.Add(CertificateTrustStore.Endpoint(device.Address, device.Rdp.Port, via));
        if (device.Vnc is not null) result.AddRange([CertificateTrustStore.Endpoint(device.Address, device.Vnc.Port, via), CertificateTrustStore.MacEndpoint(device.Address, device.Vnc.Port, via)]);
        return result;
    }

    internal bool IsTrusted(Device device)
    {
        try { return TrustedEndpoints(device).Exists(e => Trust.Find(e) is not null); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    internal void Distrust(Device device)
    {
        try
        {
            TrustedEndpoints(device).ForEach(Trust.Remove);
            Tell("已经忘记它的身份", "下次连接时会重新请你核对");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { Warn("没有清除", e.Message); }
    }

    internal async void Wake(Device device)
    {
        try
        {
            await WakeOnLan.SendAsync(device.MacAddress);
            Tell($"已经唤醒“{device.DisplayName}”", "开机通常要等一会儿");
        }
        catch (Exception e) { Warn("没有唤醒", e.Message); } // async void：不能让程序退出
    }

    // ---------------------------------------------------------------- 在不在线

    static readonly TimeSpan PulseInterval = TimeSpan.FromSeconds(30);
    const int PulsesKept = 20;

    readonly State<Dictionary<Guid, Pulse>> _pulses = new([]);
    CancellationTokenSource? _watching;

    internal Pulse? PulseOf(Device device) => Preferences.ChecksPresence ? _pulses.Value.GetValueOrDefault(device.Id) : null;

    /// <summary>设备墙显示着的时候隔一会儿看一次；看不到它时不打扰那些设备。</summary>
    internal void WatchPresence(PostToUI post, bool on)
    {
        _watching?.Cancel();
        _watching = on ? new() : null;
        if (_watching is { } watching) _ = WatchAsync(post, watching.Token);
    }

    async Task WatchAsync(PostToUI post, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (Preferences.ChecksPresence)
                foreach (var device in Library.Devices) _ = CheckAsync(device, post, ct);
            await Task.Delay(PulseInterval, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    async Task CheckAsync(Device device, PostToUI post, CancellationToken ct)
    {
        // 要经由别的设备或代理才能到的，从这里看不见
        if (device.Ways.Count == 0 || device.ViaId is not null || device.Ssh is { Proxy: not ProxyKind.None }) return;
        var latency = await Task.Run(() => Scout.PulseAsync(device, ct), CancellationToken.None).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return;
        post(() =>
        {
            var next = new Dictionary<Guid, Pulse>(_pulses.Value);
            if (latency == Timeout.InfiniteTimeSpan) next.Remove(device.Id); // 不知道
            else next[device.Id] = new(latency, [.. (next.GetValueOrDefault(device.Id)?.History ?? []).TakeLast(PulsesKept - 1), .. latency is { } time ? [time.TotalMilliseconds] : Array.Empty<double>()]);
            _pulses.Value = next;
        });
    }
}

/// <summary>回到界面线程。</summary>
internal delegate void PostToUI(Action action);
