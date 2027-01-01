using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>把连接和凭证导出成一个文件。密码每次都要重新勾选。</summary>
public sealed partial class ExportDialog
{
    const int MinFilePassword = 8;

    public Shell Shell { get; set; } = null!;
    public ExportRequest Request { get; set; } = null!;
    Workspace Workspace => Shell.Workspace;

    readonly State<bool> _connections = new(true), _credentials = new(true), _passwords = new(false), _encrypts = new(false);
    readonly State<string> _password = new(""), _again = new(""), _error = new("");

    bool WithPasswords => _credentials.Value && _passwords.Value;

    bool _started;

    /// <summary>第一次显示之前按传进来的内容填好。</summary>
    void Start()
    {
        _started = true;
        (_connections.Value, _credentials.Value) = (!Request.OnlyCredentials, Workspace.Credentials.Count > 0);
    }

    /// <summary>带密码时默认建议加密，用户可以取消。</summary>
    void SetPasswords(bool on)
    {
        _passwords.Value = on;
        if (on) _encrypts.Value = true;
    }

    async void Export()
    {
        try
        {
            bool withPasswords = WithPasswords, encrypts = _encrypts.Value;
            string password = _password.Value;
            _error.Value =
                !_connections.Value && !_credentials.Value ? "请至少选择一项"
                : encrypts && password.Length < MinFilePassword ? $"文件密码至少 {MinFilePassword} 个字符"
                : encrypts && password != _again.Value ? "两次输入的文件密码不一样"
                : "";
            if (_error.Value.Length > 0) return;

            var package = new ExportPackage
            {
                Connections = _connections.Value ? Workspace.Profiles : [],
                Credentials = _credentials.Value ? Workspace.Credentials : [],
                Passwords = withPasswords ? ReadPasswords() : null,
            };
            int missing = withPasswords ? package.Credentials.Count - package.Passwords!.Count : 0;
            if (await Shell.SaveFileAsync("RemoteOne 导出.json", "json", () => ConnectionFiles.ToJson(package, encrypts ? password : null)) is not { } saved) return;
            Shell.CloseDialog();
            Workspace.Tell($"已导出到 {saved}" + (withPasswords ? "，含密码" : "，不含密码") + (encrypts ? "，已加密" : withPasswords ? "，没有加密，请妥善保管" : "")
                + (missing > 0 ? $"；有 {missing} 份凭证没有读到密码" : ""));
        }
        catch (Exception e) { _error.Value = "导出失败：" + e.Message; } // async void：不能让程序退出
    }

    Dictionary<Guid, string> ReadPasswords()
    {
        Dictionary<Guid, string> passwords = [];
        foreach (var credential in Workspace.Credentials)
            if (Workspace.Vault.GetPassword(credential.Id) is { } password) passwords[credential.Id] = password;
        return passwords;
    }
}
