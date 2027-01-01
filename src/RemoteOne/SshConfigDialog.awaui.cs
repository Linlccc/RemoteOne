using AwAUI.UI;
using RemoteOne.Core.Ssh;

namespace RemoteOne;

/// <summary>挑选要从系统的 SSH 配置里导入的电脑。</summary>
public sealed partial class SshConfigDialog
{
    public Shell Shell { get; set; } = null!;
    public SshConfigRequest Request { get; set; } = null!;

    readonly State<HashSet<string>> _chosen = new([]);
    readonly State<bool> _shares = new(false);
    readonly State<string> _error = new("");

    List<SshConfigHost> Chosen => [.. Request.Hosts.Where(h => _chosen.Value.Contains(h.Name))];

    bool _started;

    /// <summary>第一次显示之前按传进来的内容填好。</summary>
    void Start()
    {
        _started = true;
        _chosen.Value = [.. Request.Hosts.Where(h => !Shell.Workspace.Has(h)).Select(h => h.Name)];
    }

    void Choose(SshConfigHost host, bool on) => _chosen.Value = on ? [.. _chosen.Value, host.Name] : [.. _chosen.Value.Where(n => n != host.Name)];

    static string Describe(SshConfigHost h)
    {
        List<string> parts =
        [
            $"{h.Username}@{h.Host}" + (h.Port == 22 ? "" : $":{h.Port}"),
            h.KeyFile.Length == 0 ? "连接时填写密码" : SshAgent.IsAgent(h.KeyFile) ? "ssh-agent" : h.KeyFile,
        ];
        if (h.Jump is not null) parts.Add("经 " + h.Jump.Name);
        if (h.Forwards.Count > 0) parts.Add($"{h.Forwards.Count} 条端口转发");
        if (h.ForwardAgent) parts.Add("代理转发");
        return string.Join("，", parts);
    }

    void Import()
    {
        _error.Value = Chosen.Count == 0 ? "请至少选择一台" : Shell.Workspace.Import(Chosen, _shares.Value);
        if (_error.Value.Length == 0) Shell.CloseDialog();
    }
}
