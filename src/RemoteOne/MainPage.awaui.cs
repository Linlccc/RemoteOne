using AwAUI.Controls.Primitives;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

public partial class MainPage
{
    /// <summary>主页上打开的面板。两个面板共用同一份表单内容。</summary>
    enum Panel { None, Edit, Password }

    const int ToolbarHeight = 44;

    readonly State<List<ConnectionProfile>> _profiles = new([]);
    readonly State<Guid?> _editingId = new(null);
    readonly State<RemoteProtocol> _protocol = new(RemoteProtocol.Rdp);
    readonly State<string> _host = new(""), _port = new("3389"), _username = new(""), _password = new(""), _domain = new(""), _name = new(""), _keyFile = new("");
    readonly State<bool> _syncClipboard = new(true);
    readonly State<string> _error = new("");
    readonly State<List<SessionTab>> _tabs = new([]);
    readonly State<SessionTab?> _active = new(null);

    readonly State<Panel> _panel = new(Panel.None);
    readonly State<bool> _confirmRemove = new(false), _fullScreen = new(false), _showBar = new(false);

    ProfileStore _store = null!;
    ViewSettingsStore _viewSettings = null!;
    IDisposable? _appearance, _dropTarget;
    CertificateTrustStore _trust = null!;
    CredentialVault _vault = null!;

    /// <summary>连接列表与已信任证书的存放目录。</summary>
    public string DataDirectory { get; set; } = "";

    /// <summary>在这里找可以直接选用的 SSH 密钥。</summary>
    public string SshDirectory { get; set; } = SshKeyFile.DefaultDirectory;

    /// <summary>当前标签的命令行内容，供测试查看。</summary>
    internal Terminal? ActiveTerminal => _active.Value?.Terminal;
    internal FileBrowser? ActiveFiles => _active.Value?.Files;
    internal SessionTab? ActiveTab => _active.Value;
    internal List<SessionTab> Tabs => _tabs.Value;
    internal RemoteScreen? ActiveScreen => _active.Value?.Screen;

    /// <summary>让用户选择保存位置（参数是建议的文件名），取消时返回 null。为 null 时用框架自带的保存面板。</summary>
    public Func<string, Task<string?>>? PickSavePath { get; set; }

    /// <summary>开始拖服务器上的文件，拖完时完成；null 表示这个系统上只能在自己的窗口之间拖。</summary>
    public Func<IReadOnlyList<DraggedFile>, Element, Task<DragDropEffects>>? StartFileDrag { get; set; }

    protected override void OnMount()
    {
        Root!.Host!.WindowStateChanged += OnWindowStateChanged;
        if (OperatingSystem.IsMacOS()) _appearance = MacAppearance.Follow(Root.Host);
        if (OperatingSystem.IsMacOS()) MacFilePromises.Accept(Root.Host);
        if (OperatingSystem.IsWindows()) _dropTarget = WindowsDropTarget.Attach(Root.Host);
        Root.Input.PreviewKeyDown += CancelDragOnEscape;
        Root.Input.PreviewPointerDown += ClickPane;
        Root.Input.PreviewPointerUp += _ => { if (_ignoreClick) ForgetClickLater(); };
        if (Main is not null) { MountDetached(); return; }
        if (HostWindow is { } window) window.ClosingRequested += AskBeforeClosing;
        _store = new ProfileStore(Path.Combine(DataDirectory, "connections.json"));
        _trust = new CertificateTrustStore(Path.Combine(DataDirectory, "trusted-certificates.json"));
        _vault = new CredentialVault(DataDirectory);
        _viewSettings = new ViewSettingsStore(Path.Combine(DataDirectory, "view.json"));
        var view = _viewSettings.Load();
        _collapsed.Value = view.CollapsedGroups;
        (_look.Value, _snippets.Value) = (view.Terminal, view.Snippets);
        if (view.TerminalFontSize > 0) _fontSize.Value = Math.Clamp(view.TerminalFontSize, MinFontSize, MaxFontSize);
        try
        {
            _vault.Load();
            _credentials.Value = _vault.Items;
            _profiles.Value = _store.Load();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _error.Value = "读取保存的连接和凭证失败：" + e.Message;
        }
    }

    protected override void OnUnmount()
    {
        if (Root?.Host is { } host) host.WindowStateChanged -= OnWindowStateChanged;
        _appearance?.Dispose();
        _dropTarget?.Dispose();
        _hover.Cancel();
        _scroller.Stop();
        foreach (var tab in _tabs.Value) tab.Disconnect();
        if (Main is not null) Main._windows.Value = [.. Main._windows.Value.Where(p => p != this)];
    }

    // ---------------------------------------------------------------- 编辑

    void AddProfile()
    {
        NewProfile();
        _panel.Value = Panel.Edit;
    }

    List<string> FindKeys() => [.. SshKeyFile.Find(SshDirectory), .. SshAgent.IsAvailable ? [SshAgent.KeyFile] : Array.Empty<string>()];

    /// <summary>选用找到的密钥，再点一次取消。</summary>
    static void UseKey(State<string> target, string path) => target.Value = target.Value.Trim() == path ? "" : path;

    async void PickKeyFile(State<string> target)
    {
        try
        {
            if (await Root!.Host!.Platform.Files.OpenFilesAsync(new FilePickerOptions { Title = "选择 SSH 私钥" }) is [{ Path: { Length: > 0 } path }, ..]) target.Value = path;
        }
        catch (Exception e) { (_managing.Value ? _credentialError : _error).Value = "选择文件失败：" + e.Message; } // async void：不能让程序退出
    }

    void OpenProfile(ConnectionProfile profile)
    {
        Edit(profile);
        _panel.Value = Panel.Edit;
    }

    void ClosePanel()
    {
        NewProfile(); // 不留下填到一半的密码
        _panel.Value = Panel.None;
    }

    /// <summary>面板打开后可以直接输入，Esc 也才能收到。</summary>
    internal static void FocusField(FocusScopeAutoFocusEvent e, string id)
    {
        if (Search(e.Container, id) is not { } field) return;
        e.PreventDefault();
        field.Focus();
    }

    static Element? Search(Element parent, string id)
    {
        if (parent.Id == id) return parent;
        foreach (var child in parent.Children)
            if (Search(child, id) is { } found) return found;
        return null;
    }

    void ClosePanelOnEscape(KeyEvent e)
    {
        if (e.Key == "Escape") ClosePanel();
    }

    void NewProfile() => Edit(new ConnectionProfile { Port = ConnectionProfile.DefaultPort(RemoteProtocol.Rdp) }, saved: false);

    void Edit(ConnectionProfile profile) => Edit(profile, saved: true);

    void Edit(ConnectionProfile profile, bool saved)
    {
        _editingId.Value = saved ? profile.Id : null;
        _protocol.Value = profile.Protocol;
        _host.Value = profile.Host;
        _port.Value = profile.Port.ToString();
        _username.Value = profile.Username;
        _domain.Value = profile.Domain;
        _name.Value = profile.Name;
        _keyFile.Value = profile.KeyFile;
        _knownKeys.Value = FindKeys();
        _group.Value = profile.Group;
        _syncClipboard.Value = profile.SyncClipboard;
        EditOptions(profile);
        SelectCredential(profile.CredentialId);
        _confirmRemove.Value = false;
        _error.Value = "";
    }

    void SetProtocol(RemoteProtocol protocol)
    {
        // 端口还是默认值时跟着协议走，用户改过的不动
        if (_port.Value == ConnectionProfile.DefaultPort(_protocol.Value).ToString())
            _port.Value = ConnectionProfile.DefaultPort(protocol).ToString();
        _protocol.Value = protocol;
    }

    ConnectionProfile? ReadForm()
    {
        string host = _host.Value.Trim();
        if (host.Length == 0) { _error.Value = "请填写主机名或 IP 地址"; return null; }
        if (!int.TryParse(_port.Value, out int port) || port is < 1 or > 65535) { _error.Value = "端口应是 1 到 65535 的数字"; return null; }
        if (_macAddress.Value.Trim() is { Length: > 0 } mac && !WakeOnLan.IsValid(mac)) { _error.Value = "网卡地址应是 12 位十六进制，例如 AA:BB:CC:DD:EE:FF"; return null; }
        if (_protocol.Value == RemoteProtocol.Ssh && !AddForward()) { _moreOptions.Value = true; return null; }
        if (FindOptionError() is { } problem) { (_error.Value, _moreOptions.Value) = (problem, true); return null; }
        _error.Value = "";
        var credential = SelectedCredential;
        string username = credential?.Username ?? _username.Value.Trim(), domain = credential?.Domain ?? _domain.Value.Trim();
        return ReadOptions(new ConnectionProfile
        {
            Id = _editingId.Value ?? Guid.NewGuid(),
            Name = _name.Value.Trim(),
            Group = _group.Value.Trim(),
            IsFavorite = _profiles.Value.Find(p => p.Id == _editingId.Value)?.IsFavorite ?? false,
            Protocol = _protocol.Value,
            Host = host,
            Port = port,
            Username = username,
            Domain = _protocol.Value == RemoteProtocol.Rdp ? domain : "",
            CredentialId = credential?.Id,
            KeyFile = _protocol.Value == RemoteProtocol.Ssh && credential is null ? _keyFile.Value.Trim() : "",
            SyncClipboard = _syncClipboard.Value,
        });
    }

    void Save()
    {
        if (ReadForm() is not { } profile) return;
        try { profile = Remember(profile); }
        catch (Exception e) { _error.Value = "保存密码失败：" + e.Message; return; }
        if (!Store(profile)) return;
        if (!Matches(profile)) _search.Value = ""; // 刚保存的要看得到
        ClosePanel();
    }

    bool Store(ConnectionProfile profile)
    {
        List<ConnectionProfile> next = [.. _profiles.Value];
        int index = next.FindIndex(p => p.Id == profile.Id);
        if (index >= 0) next[index] = profile;
        else next.Add(profile);
        return Store(next);
    }

    /// <summary>第一次点只要求确认。</summary>
    void Delete()
    {
        if (!_confirmRemove.Value) { _confirmRemove.Value = true; return; }
        if (Store([.. _profiles.Value.Where(p => p.Id != _editingId.Value)])) ClosePanel();
    }

    bool Store(List<ConnectionProfile> next)
    {
        try
        {
            _store.Save(next);
            _profiles.Value = next;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _error.Value = "保存失败：" + e.Message;
            return false;
        }
    }

    // ---------------------------------------------------------------- 会话

    (int Width, int Height) ScreenSize()
    {
        var viewport = Root!.RootElement.GetBoundingClientRect();
        return ((int)viewport.Width, (int)viewport.Height - (_fullScreen.Value ? 0 : ToolbarHeight));
    }

    /// <summary>点列表里的电脑：已经连着就切过去；缺密码时只问密码，不打开整张表单。</summary>
    void ConnectTo(ConnectionProfile profile)
    {
        if (TabOf(profile) is { } tab)
        {
            var page = Pages.Find(p => p._tabs.Value.Contains(tab))!; // 可能在独立窗口里
            if (tab.Session is not null)
            {
                page.Activate(tab);
                if (page != this) page.HostWindow?.Activate();
                return;
            }
            page.Close(tab); // 断开的重新连一次，用现在保存的内容
        }
        Edit(profile);
        bool asks = profile.Protocol switch
        {
            RemoteProtocol.Rdp => true,
            RemoteProtocol.Vnc => profile.Username.Length > 0,
            _ => profile.KeyFile.Length == 0, // 用密钥时一般不用填什么，需要口令再问
        };
        if (profile.CredentialId is null && asks) _panel.Value = Panel.Password;
        else Connect();
    }

    void Connect()
    {
        if (Root is not { Host: { Dispatcher: { } dispatcher } host }) return;
        if (ReadForm() is not { } profile) { _panel.Value = Panel.Edit; return; } // 地址之类的内容不对，要在完整表单里改
        string password = _password.Value, keyFile;
        SshTarget? jump;
        try
        {
            bool isRdp = profile.Protocol == RemoteProtocol.Rdp, isSsh = profile.Protocol == RemoteProtocol.Ssh;
            keyFile = SelectedCredential?.KeyFile ?? profile.KeyFile;
            if (keyFile.Length > 0 && !isSsh)
            {
                Refuse($"凭证“{SelectedCredential!.DisplayName}”用的是 SSH 密钥，不能用来登录 {profile.Protocol.ToString().ToUpperInvariant()}");
                return;
            }
            if (SelectedCredential is { } credential && !_askPassword.Value)
            {
                if (_vault.GetPassword(credential.Id) is { } saved && (saved.Length > 0 || !isRdp)) password = saved;
                else if (keyFile.Length > 0) password = ""; // 多数密钥没有口令，需要时下面会问
                else
                {
                    _askPassword.Value = true;
                    _error.Value = $"没有读到“{credential.DisplayName}”的密码，请填写";
                    if (_panel.Value == Panel.None) _panel.Value = Panel.Password;
                    return;
                }
            }
            if (isRdp && (profile.Username.Length == 0 || password.Length == 0))
            {
                _error.Value = "RDP 需要用户名和密码";
                return;
            }
            if (isSsh)
            {
                if (profile.Username.Length == 0)
                {
                    Refuse(SelectedCredential is null ? "SSH 需要用户名" : $"凭证“{SelectedCredential.DisplayName}”里没有用户名，SSH 需要填写");
                    return;
                }
                if (keyFile.Length == 0 && password.Length == 0) { Refuse("请填写密码，或选择密钥文件"); return; }
                if (NeedsPassphrase(keyFile, password))
                {
                    _askPassword.Value = SelectedCredential is not null;
                    _needsPassphrase.Value = true;
                    Refuse("这个密钥需要口令");
                    return;
                }
            }
            jump = ResolveJump(profile);
            if (SelectedCredential is { } completed && _askPassword.Value) _vault.Save(completed, password);
            profile = Remember(profile);
        }
        catch (RemoteSessionException e) { Refuse(e.Message); return; } // 密钥文件有问题
        catch (Exception e) // 文件出错要变成提示，否则进程会退出
        {
            _error.Value = "读写凭证失败：" + e.Message;
            if (_panel.Value == Panel.None) _panel.Value = Panel.Password;
            return;
        }

        // 连接过的都留在列表里；没有选中已保存的连接时，同一台电脑和账户不重复添加
        if (_editingId.Value is null && _profiles.Value.Find(p => IsSameTarget(p, profile)) is { } known)
            profile = profile with
            {
                Id = known.Id,
                IsFavorite = known.IsFavorite,
                Name = profile.Name.Length > 0 ? profile.Name : known.Name,
                Group = profile.Group.Length > 0 ? profile.Group : known.Group,
            };
        Store(profile);
        string error = _error.Value;

        var tab = new SessionTab(profile, new Credentials(profile.Username, password, profile.Domain, keyFile), host, dispatcher, _trust, jump,
            profile.FilesId is { } files ? () => ResolveLink(files, "传文件用的连接") : null, () => _look.Value);
        tab.Ended += Close;
        ClosePanel(); // 密码已交给标签
        _error.Value = error;
        _tabs.Value = [.. _tabs.Value, tab];
        Activate(tab);
        Reconnect(tab);
    }

    /// <summary>还不能连接：留在打开着的面板里说明原因，没有面板时打开能修改的那个。</summary>
    void Refuse(string error)
    {
        _error.Value = error;
        if (_panel.Value == Panel.None) _panel.Value = _needsPassphrase.Value ? Panel.Password : Panel.Edit;
    }

    static bool IsSameTarget(ConnectionProfile a, ConnectionProfile b) =>
        a.Protocol == b.Protocol && a.Port == b.Port && a.Username == b.Username && a.Domain == b.Domain && a.JumpId == b.JumpId
        && a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase);

    internal void Reconnect(SessionTab tab)
    {
        var (width, height) = ScreenSize();
        tab.Connect(width, height);
    }

    /// <summary>切换标签；null 表示回到连接列表，已有会话在后台继续。</summary>
    void Activate(SessionTab? tab)
    {
        if (ReferenceEquals(_active.Value, tab)) return;
        bool visible = tab is not null && _active.Value is { } shown && LayoutOf(shown).Items.Contains(tab);
        if (_active.Value is { } previous) previous.IsActive = false;
        if (_searching.Value) CloseSearch();
        _active.Value = tab;
        _showBar.Value = false;
        _tool.Value = Tool.None;
        _showKeys.Value = false;
        if (tab is null) return;
        tab.IsActive = true;
        ShowTitle();
        // 已经显示着的不会重新出现，焦点要自己给；点在画面里切过来时，点到什么就由什么拿焦点
        if (visible) Root?.Host?.Dispatcher?.Post(() => { if (_active.Value == tab && !_clickedPane) tab.FocusRemote(); });
    }

    bool _clickedPane;

    /// <summary>点分屏里的另一格就切换过去；画面和命令行自己会处理点击，所以要先看到。</summary>
    void ClickPane(PointerEvent e)
    {
        if (_active.Value is not { } active) return;
        SessionTab? tab = null;
        for (var element = e.Target as Element; element is not null && tab is null; element = element.Parent)
            if (element.Id is { } id && id.StartsWith("pane-tab-item-", StringComparison.Ordinal)) tab = _tabs.Value.Find(t => "pane-" + TabId(t) == id);
        if (tab is null || tab == active) return;
        _clickedPane = true;
        Activate(tab);
        Root?.Host?.Dispatcher?.Post(() => _clickedPane = false);
    }

    internal void Close(SessionTab tab)
    {
        if (!_tabs.Value.Contains(tab)) return; // 用户已经关掉，这是会话随后的结束通知
        Take(tab);
        tab.Disconnect();
        CloseIfEmpty();
    }

    /// <summary>连接失败后回到表单修改，密码一并带回去。表单在主窗口里。</summary>
    internal void EditFailed(SessionTab tab)
    {
        Owner.EditAgain(tab);
        Close(tab);
    }

    void EditAgain(SessionTab tab)
    {
        Edit(tab.Profile, saved: _profiles.Value.Any(p => p.Id == tab.Profile.Id));
        if (tab.Profile.CredentialId is null) _password.Value = tab.Password;
        _managing.Value = false;
        _panel.Value = Panel.Edit;
        Activate(null);
        HostWindow?.Activate();
    }

    /// <summary>全屏显示远程画面时工具栏收起来，由顶部的小按钮叫出。</summary>
    bool IsImmersive => _fullScreen.Value && _active.Value?.Session is not null;

    void OnWindowStateChanged(WindowState state)
    {
        _fullScreen.Value = state == WindowState.FullScreen;
        _showBar.Value = false;
    }

    void ToggleBar()
    {
        _showBar.Value = !_showBar.Value;
        _active.Value?.FocusRemote();
    }

    void ToggleFullScreen()
    {
        if (HostWindow is { } window)
            window.WindowState = window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
    }
}
