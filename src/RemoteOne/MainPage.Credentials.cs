using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>主页里与凭证有关的部分：连接表单上的选择，以及凭证的新建、修改和删除。</summary>
public sealed partial class MainPage
{
    readonly State<List<SavedCredential>> _credentials = new([]);

    // 连接表单
    readonly State<Guid?> _credentialId = new(null);
    readonly State<bool> _remember = new(false), _askPassword = new(false);

    // 凭证页
    readonly State<bool> _managing = new(false), _credentialOpen = new(false), _confirmDelete = new(false);
    readonly State<Guid?> _credentialEditing = new(null);
    readonly State<string> _credentialName = new(""), _credentialUsername = new(""), _credentialPassword = new(""), _credentialDomain = new(""), _credentialKeyFile = new("");
    readonly State<string> _credentialError = new("");

    SavedCredential? SelectedCredential => _credentials.Value.Find(c => c.Id == _credentialId.Value);

    List<string> CredentialChoices => ["每次询问密码", .. _credentials.Value.Select(c => c.DisplayName)];

    int CredentialIndex => _credentials.Value.FindIndex(c => c.Id == _credentialId.Value) + 1;

    void SelectCredential(int index) => SelectCredential(index > 0 ? _credentials.Value[index - 1].Id : null);

    void SelectCredential(Guid? id)
    {
        _credentialId.Value = id;
        _password.Value = "";
        _remember.Value = _askPassword.Value = _needsPassphrase.Value = false;
    }

    /// <summary>勾选了“保存为凭证”时，把表单里的账户和密码存成新凭证并让连接使用它。</summary>
    ConnectionProfile Remember(ConnectionProfile profile)
    {
        if (!_remember.Value || profile.CredentialId is not null) return profile;
        var credential = new SavedCredential
        {
            Name = profile.Username.Length > 0 ? $"{profile.Username}@{profile.Host}" : profile.Host,
            Username = profile.Username,
            Domain = profile.Domain,
            KeyFile = profile.KeyFile,
        };
        _vault.Save(credential, _password.Value.Length > 0 ? _password.Value : null);
        _credentials.Value = _vault.Items;
        return profile with { CredentialId = credential.Id, KeyFile = "" };
    }

    // ---------------------------------------------------------------- 凭证页

    void ShowConnections() => _managing.Value = _credentialOpen.Value = false;

    void ShowCredentials() => _managing.Value = true;

    void OpenCredential(SavedCredential? credential)
    {
        _managing.Value = _credentialOpen.Value = true;
        EditCredential(credential);
    }

    /// <summary>从连接表单里点“修改凭证”过来的，关掉后回到那张表单，填到一半的内容还在。</summary>
    void CloseCredential()
    {
        EditCredential(null);
        _credentialOpen.Value = false;
        if (_panel.Value == Panel.Edit) _managing.Value = false;
    }

    void CloseCredentialOnEscape(KeyEvent e)
    {
        if (e.Key == "Escape") CloseCredential();
    }

    void EditCredential(SavedCredential? credential)
    {
        _credentialEditing.Value = credential?.Id;
        _credentialName.Value = credential?.Name ?? "";
        _credentialUsername.Value = credential?.Username ?? "";
        _credentialDomain.Value = credential?.Domain ?? "";
        _credentialKeyFile.Value = credential?.KeyFile ?? "";
        _knownKeys.Value = SshKeyFile.Find(SshDirectory);
        _credentialPassword.Value = _credentialError.Value = "";
        _confirmDelete.Value = false;
    }

    string CredentialPasswordLabel => (_credentialKeyFile.Value.Trim().Length > 0, _credentialEditing.Value is null) switch
    {
        (false, true) => "密码",
        (false, false) => "新密码（留空表示不修改）",
        (true, true) => "密钥口令（没有可留空）",
        (true, false) => "新的密钥口令（留空表示不修改）",
    };

    int UseCount(Guid? id) => _profiles.Value.Count(p => p.CredentialId is not null && p.CredentialId == id);

    void SaveCredential()
    {
        string password = _credentialPassword.Value;
        bool isNew = _credentialEditing.Value is null;
        var credential = new SavedCredential
        {
            Id = _credentialEditing.Value ?? Guid.NewGuid(),
            Name = _credentialName.Value.Trim(),
            Username = _credentialUsername.Value.Trim(),
            Domain = _credentialDomain.Value.Trim(),
            KeyFile = _credentialKeyFile.Value.Trim(),
        };
        if (credential.Username.Length == 0 && password.Length == 0 && isNew)
        {
            _credentialError.Value = "请填写用户名或密码";
            return;
        }
        try { _vault.Save(credential, password.Length > 0 ? password : null); }
        catch (Exception e) { _credentialError.Value = "保存失败：" + e.Message; return; }
        _credentials.Value = _vault.Items;
        CloseCredential();
    }

    /// <summary>第一次点只要求确认。删除后，用它的连接改为每次询问密码。</summary>
    void DeleteCredential()
    {
        if (_credentialEditing.Value is not { } id) return;
        if (!_confirmDelete.Value) { _confirmDelete.Value = true; return; }
        try { _vault.Delete(id); }
        catch (Exception e) { _credentialError.Value = "删除失败：" + e.Message; return; }
        _credentials.Value = _vault.Items;
        if (UseCount(id) > 0) Store([.. _profiles.Value.Select(p => p.CredentialId == id ? p with { CredentialId = null } : p)]);
        if (_credentialId.Value == id) SelectCredential(null);
        CloseCredential();
    }
}
