using AwAUI.UI;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>只缺密码时用的小对话框。</summary>
public sealed partial class PasswordDialog
{
    public Shell Shell { get; set; } = null!;
    public PasswordRequest Request { get; set; } = null!;
    Workspace Workspace => Shell.Workspace;

    readonly State<string> _username = new(""), _password = new(""), _error = new("");
    readonly State<bool> _remember = new(false);

    SavedCredential? Credential => Workspace.CredentialOf(Request.Profile);

    ConnectionProfile Filled => Credential is null ? Request.Profile with { Username = _username.Value.Trim() } : Request.Profile;

    bool _started;

    /// <summary>第一次显示之前按传进来的内容填好。</summary>
    void Start()
    {
        _started = true;
        (_username.Value, _error.Value) = (Request.Profile.Username, Request.Error);
    }

    internal static string LabelFor(ConnectionProfile profile, SavedCredential? credential) =>
        profile.Protocol != RemoteProtocol.Ssh ? "密码" : (credential?.KeyFile ?? profile.KeyFile.Trim()) switch
        {
            "" => "密码",
            var key when SshAgent.IsAgent(key) => "密码（用 ssh-agent 时不填）",
            _ => "密钥口令（没有可留空）",
        };

    void Connect()
    {
        try { Shell.Connect(Filled, _password.Value, _remember.Value); }
        catch (NotReadyException e) when (e.Missing == Missing.Settings) { Shell.Show(new EditRequest(Filled, _password.Value, e.Message)); }
        catch (NotReadyException e) { _error.Value = e.Message; }
    }
}
