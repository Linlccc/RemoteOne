using System.Globalization;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>SSH 专用的部分：关联的连接、端口转发、终端的搜索和字号。</summary>
public sealed partial class MainPage
{
    const int DefaultFontSize = 14, MinFontSize = 8, MaxFontSize = 40;

    // ---------------------------------------------------------------- 关联的 SSH 连接：跳板机，以及给画面会话传文件的

    readonly State<Guid?> _jumpId = new(null), _filesId = new(null);
    readonly State<bool> _forwardAgent = new(false);

    /// <summary>可以关联的：列表里其他的 SSH 连接。</summary>
    List<ConnectionProfile> SshHosts => [.. _profiles.Value.Where(p => p.Protocol == RemoteProtocol.Ssh && p.Id != _editingId.Value)];

    bool IsMissing(State<Guid?> link) => link.Value is { } id && !SshHosts.Exists(p => p.Id == id);

    List<string> LinkChoices(State<Guid?> link, string none) =>
        [none, .. SshHosts.Select(p => p.DisplayName), .. IsMissing(link) ? ["（已经从列表里删除）"] : Array.Empty<string>()];

    int LinkIndex(State<Guid?> link) => IsMissing(link) ? SshHosts.Count + 1 : SshHosts.FindIndex(p => p.Id == link.Value) + 1;

    void SelectLink(State<Guid?> link, int index)
    {
        if (index >= 0 && index <= SshHosts.Count) link.Value = index == 0 ? null : SshHosts[index - 1].Id;
    }

    SshTarget? ResolveJump(ConnectionProfile profile, params Guid[] visited) =>
        profile.JumpId is { } id ? ResolveLink(id, profile.Protocol == RemoteProtocol.Ssh ? "跳板机" : "SSH 连接", [.. visited, profile.Id]) : null;

    /// <summary>关联的连接用它自己保存的登录方式，连接时没有机会再问，缺什么要先说清楚。</summary>
    SshTarget ResolveLink(Guid id, string role, params Guid[] visited)
    {
        if (visited.Contains(id)) throw new RemoteSessionException("跳板机的设置绕了一圈又回到自己，请修改其中一条");
        var link = _profiles.Value.Find(p => p.Id == id && p.Protocol == RemoteProtocol.Ssh)
            ?? throw new RemoteSessionException($"选用的{role}已经从列表里删除，请重新选择");
        var credential = _credentials.Value.Find(c => c.Id == link.CredentialId);
        string username = credential?.Username ?? link.Username, keyFile = credential?.KeyFile ?? link.KeyFile;
        string password = (credential is null ? null : _vault.GetPassword(credential.Id)) ?? "";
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

    // ---------------------------------------------------------------- 端口转发

    readonly State<List<PortForward>> _forwards = new([]);
    readonly State<PortForwardKind> _forwardKind = new(PortForwardKind.Local);
    readonly State<string> _forwardListen = new(""), _forwardTarget = new("");

    string ForwardHint => _forwardKind.Value switch
    {
        PortForwardKind.Local => "访问本机的这个端口，等于由服务器去访问目标。目标只写端口时，指服务器自己。",
        PortForwardKind.Remote => "在服务器上访问这个端口，等于由本机去访问目标。服务器上的其他用户也能用它，请只对信任的服务器打开。",
        _ => "把程序的 SOCKS5 代理设成 127.0.0.1 和这个端口，它的网络访问就由服务器发出。",
    };

    void EditSsh(ConnectionProfile profile)
    {
        (_jumpId.Value, _filesId.Value) = (profile.JumpId, profile.FilesId);
        _forwardAgent.Value = profile.ForwardAgent;
        _forwards.Value = profile.Forwards ?? [];
        _forwardKind.Value = PortForwardKind.Local;
        _forwardListen.Value = _forwardTarget.Value = "";
    }

    void RemoveForward(PortForward forward) => _forwards.Value = [.. _forwards.Value.Where(f => f != forward)];

    /// <summary>填到一半没点“添加”就保存时也算上；内容不对时返回 false。</summary>
    bool AddForward()
    {
        string listen = _forwardListen.Value.Trim(), target = _forwardTarget.Value.Trim();
        if (listen.Length == 0 && target.Length == 0) return true;
        var (host, port) = ("", 0);
        if (_forwardKind.Value != PortForwardKind.Dynamic)
        {
            int colon = target.LastIndexOf(':');
            host = colon < 0 ? "127.0.0.1" : target[..colon].Trim('[', ']', ' ');
            _ = int.TryParse(target[(colon + 1)..], out port);
        }
        var forward = new PortForward(_forwardKind.Value, int.TryParse(listen, out int number) ? number : 0, host, port);
        if (!forward.IsValid)
        {
            _error.Value = forward.Kind == PortForwardKind.Dynamic ? "代理的端口应是 1 到 65535 的数字" : "端口转发要填写监听的端口和目标，目标的写法是“地址:端口”";
            return false;
        }
        bool isRemote = forward.Kind == PortForwardKind.Remote;
        if (_forwards.Value.Exists(f => f.ListenPort == forward.ListenPort && f.Kind == PortForwardKind.Remote == isRemote))
        {
            _error.Value = $"端口 {forward.ListenPort} 已经在转发列表里";
            return false;
        }
        _forwards.Value = [.. _forwards.Value, forward];
        _forwardListen.Value = _forwardTarget.Value = _error.Value = "";
        return true;
    }

    // ---------------------------------------------------------------- 终端

    readonly State<int> _fontSize = new(DefaultFontSize);
    readonly State<bool> _searching = new(false);
    readonly State<string> _terminalSearch = new("");
    internal bool Searching => _searching.Value;
    internal string SearchText => _terminalSearch.Value;
    internal bool ShowsKeys => _showKeys.Value && (!IsImmersive || _showBar.Value);

    /// <summary>全屏时叫出了工具栏，它盖在画面上面。</summary>
    internal bool HasFloatingBar => IsImmersive && _showBar.Value;

    readonly State<int> _searchStep = new(0); // 结果的序号在终端里，换了一个后用它触发重画

    void SaveView() => _viewSettings.Save(new() { CollapsedGroups = _collapsed.Value, TerminalFontSize = _fontSize.Value, Terminal = _look.Value, Snippets = _snippets.Value });

    readonly State<TerminalLook> _look = new(new());
    readonly State<List<Snippet>> _snippets = new([]);
    readonly State<bool> _broadcast = new(false);
    internal State<TerminalLook> Look => Owner._look;
    internal List<Snippet> Snippets => Owner._snippets.Value;

    internal void SetLook(TerminalLook look)
    {
        Look.Value = look;
        Owner.SaveView();
    }

    // 值保存在设置里，界面上按顺序列出
    internal static readonly int[] ScrollbackChoices = [1_000, 10_000, 50_000, 100_000];
    internal static readonly string[] CursorNames = ["默认", "方块", "竖线", "下划线"];
    internal static int ScrollbackIndex(TerminalLook look) => look.Scrollback == 0 ? 1 : Array.IndexOf(ScrollbackChoices, look.Scrollback);

    // ---------------------------------------------------------------- 常用命令

    readonly State<string> _snippetName = new(""), _snippetCommand = new("");
    internal State<string> SnippetName => _snippetName;
    internal State<string> SnippetCommand => _snippetCommand;

    internal void AddSnippet()
    {
        if (_snippetCommand.Value.Trim() is not { Length: > 0 } command) return;
        string name = _snippetName.Value.Trim();
        SetSnippets([.. Snippets, new(name.Length > 0 ? name : command, command)]);
        (_snippetName.Value, _snippetCommand.Value) = ("", "");
    }

    internal void RemoveSnippet(Snippet snippet) => SetSnippets([.. Snippets.Where(s => !ReferenceEquals(s, snippet))]);

    void SetSnippets(List<Snippet> snippets)
    {
        Owner._snippets.Value = snippets;
        Owner.SaveView();
    }

    internal void RunSnippet(SessionTab tab, Snippet snippet)
    {
        SendInput(tab, System.Text.Encoding.UTF8.GetBytes(snippet.Command.ReplaceLineEndings("\r") + "\r"));
        tab.FocusRemote();
    }

    // ---------------------------------------------------------------- 同时输入

    /// <summary>分屏里的其他命令行也收到同样的输入。</summary>
    internal bool Broadcasts => _broadcast.Value;

    internal bool CanBroadcast(SessionTab tab) => LayoutOf(tab).Items.Count(t => t.Terminal is not null) > 1;

    internal void ToggleBroadcast()
    {
        _broadcast.Value = !_broadcast.Value;
        _active.Value?.FocusRemote();
    }

    internal void SendInput(SessionTab tab, byte[] input)
    {
        if (!_broadcast.Value || !CanBroadcast(tab)) { tab.Terminal?.Session.Write(input); return; }
        foreach (var other in LayoutOf(tab).Items) other.Terminal?.Session.Write(input);
    }

    void SetFontSize(int size)
    {
        FontSize.Value = Math.Clamp(size, MinFontSize, MaxFontSize);
        Owner.SaveView();
        if (!_searching.Value) _active.Value?.FocusRemote(); // 点了工具栏上的按钮后继续打字
    }

    /// <summary>终端里的快捷键：Mac 用 Command，其他系统用 Ctrl（查找要加 Shift，因为 Ctrl+F 是命令行自己的按键）。</summary>
    internal bool TerminalShortcut(KeyEvent e)
    {
        var modifiers = e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta | KeyModifiers.Shift);
        var main = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var plain = modifiers & ~KeyModifiers.Shift;
        if (plain != main) return false;
        switch (e.Key.ToLowerInvariant())
        {
            case "f" when OperatingSystem.IsMacOS() ? modifiers == main : modifiers == (main | KeyModifiers.Shift): OpenSearch(); return true;
            case "=" or "+": SetFontSize(FontSize.Value + 1); return true;
            case "-" when modifiers == main: SetFontSize(FontSize.Value - 1); return true;
            case "0" when modifiers == main: SetFontSize(DefaultFontSize); return true;
            default: return false;
        }
    }

    void OpenSearch() => _searching.Value = true;

    internal void CloseSearch()
    {
        _searching.Value = false;
        _terminalSearch.Value = "";
        foreach (var tab in _tabs.Value) tab.Terminal?.Screen.Search("");
        _active.Value?.FocusRemote();
    }

    internal void SearchTerminal(string text)
    {
        _terminalSearch.Value = text;
        _active.Value?.Terminal?.Screen.Search(text);
        _searchStep.Value++;
    }

    internal void NextResult(bool forward)
    {
        if (_active.Value?.Terminal?.Screen is not { } screen) return;
        if (forward) screen.NextMatch(); else screen.PreviousMatch();
        _searchStep.Value++;
    }

    internal void SearchKey(KeyEvent e)
    {
        if (e.Key == "Escape") CloseSearch();
        else if (e.Key == "Enter") NextResult(forward: (e.Modifiers & KeyModifiers.Shift) != 0);
        else return;
        e.PreventDefault();
    }

    internal string SearchCount(Terminal terminal)
    {
        _ = _searchStep.Value;
        if (_terminalSearch.Value.Length == 0) return "";
        return terminal.Screen.CaptureFrame().Search is { TotalMatches: > 0 } found
            ? string.Create(CultureInfo.InvariantCulture, $"{(found.SelectedIndex ?? 0) + 1} / {found.TotalMatches}") : "没有找到";
    }
}
