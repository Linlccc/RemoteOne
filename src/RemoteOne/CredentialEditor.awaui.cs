using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>新建、修改和删除一份凭证。</summary>
public sealed partial class CredentialEditor
{
    public Workspace Workspace { get; set; } = null!;

    /// <summary>null 表示新建。</summary>
    public SavedCredential? Credential { get; set; }
    public Action? OnClose { get; set; }

    readonly State<string> _name = new(""), _username = new(""), _password = new(""), _domain = new(""), _keyFile = new(""), _error = new("");
    readonly State<bool> _confirms = new(false);
    List<string> _keys = [];

    bool _started;

    /// <summary>第一次显示之前按传进来的内容填好。</summary>
    void Start()
    {
        _started = true;
        _keys = Workspace.FindKeys();
        if (Credential is { } c) (_name.Value, _username.Value, _domain.Value, _keyFile.Value) = (c.Name, c.Username, c.Domain, c.KeyFile);
    }

    string PasswordLabel => (_keyFile.Value.Trim().Length > 0, Credential is null) switch
    {
        (false, true) => "密码",
        (false, false) => "新密码（留空表示不修改）",
        (true, true) => "密钥口令（没有可留空）",
        (true, false) => "新的密钥口令（留空表示不修改）",
    };

    void Save()
    {
        string password = _password.Value;
        var credential = new SavedCredential
        {
            Id = Credential?.Id ?? Guid.NewGuid(),
            Name = _name.Value.Trim(), Username = _username.Value.Trim(), Domain = _domain.Value.Trim(), KeyFile = _keyFile.Value.Trim(),
        };
        if (credential.Username.Length == 0 && password.Length == 0 && Credential is null) { _error.Value = "请填写用户名或密码"; return; }
        try { Workspace.Save(credential, password.Length > 0 ? password : null); }
        catch (Exception e) { _error.Value = "保存失败：" + e.Message; return; }
        OnClose?.Invoke();
    }

    /// <summary>第一次点只要求确认：密码删掉后找不回来，不像连接那样可以撤销。</summary>
    void Delete()
    {
        if (!_confirms.Value) { _confirms.Value = true; return; }
        try { Workspace.DeleteCredential(Credential!.Id); }
        catch (Exception e) { _error.Value = "删除失败：" + e.Message; return; }
        OnClose?.Invoke();
    }
}
