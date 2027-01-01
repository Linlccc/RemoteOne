using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteOne.Core.Ssh;

/// <summary>
/// 打开命令行，并在启动 shell 之前设置环境变量、打开代理转发。SSH.NET 没有公开这一步，
/// 所以这里照它自己打开命令行的步骤做，中间多一步。升级 SSH.NET 后由测试检查这些内部成员还在不在。
/// </summary>
static class SshShell
{
    const string Channel = "Renci.SshNet.Channels.ChannelSession, Renci.SshNet";
    const string BaseChannel = "Renci.SshNet.Channels.Channel, Renci.SshNet";
    const string Session = "Renci.SshNet.ISession, Renci.SshNet";

    static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    static readonly ConcurrentDictionary<string, string?> Known = [];

    static readonly FieldInfo ChannelField = typeof(ShellStream).GetField("_channel", BindingFlags.NonPublic | BindingFlags.Instance)!;

    public static ShellStream Open(SshClient client, uint columns, uint rows, int bufferSize, string? characterType,
        IReadOnlyList<(string Name, string Value)> environment, SshAgentForwarding? agent, out bool forwardsAgent)
    {
        forwardsAgent = false;
        if (characterType is null && agent is null && environment.Count == 0) return client.CreateShellStream("xterm-256color", columns, rows, 0, 0, bufferSize);
        var shell = Create(GetSession(client), bufferSize, noTerminal: false);
        try
        {
            object channel = ChannelField.GetValue(shell)!;
            OpenChannel(channel);
            forwardsAgent = agent?.Request(LocalNumber(channel), RemoteNumber(channel)) == true;
            if (characterType is not null) SetEnvironment(channel, "LC_CTYPE", characterType); // 服务器可以不接受，那就和没设置一样
            foreach (var (name, value) in environment) SetEnvironment(channel, name, value);
            if (!RequestTerminal(channel, "xterm-256color", columns, rows, 0, 0, null)) throw new SshException("服务器不提供终端");
            if (!RequestShell(channel)) throw new SshException("服务器不允许启动 shell");
            return shell;
        }
        catch
        {
            shell.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 远端没有设置成 UTF-8 时（macOS 的 SSH 登录就是这样），ls 等程序会把中文显示成问号。
    /// 这时从远端已有的语言设置里选一个 UTF-8 的；已经是 UTF-8 或问不出来时返回 null，不改动。
    /// </summary>
    /// <param name="server">同一台服务器问过一次就记住，再连时不用多等一个来回。</param>
    public static async Task<string?> FindCharacterTypeAsync(SshClient client, string server, CancellationToken ct)
    {
        if (Known.TryGetValue(server, out string? known)) return known;
        // 路由器之类的设备不一定允许多开一个通道，不去试
        if (client.ConnectionInfo.ServerVersion?.Contains("OpenSSH", StringComparison.OrdinalIgnoreCase) != true) return null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(ProbeTimeout);
        try
        {
            using var command = client.CreateCommand("sh -c 'locale charmap && locale -a'");
            await command.ExecuteAsync(stop.Token);
            return command.Result.Length == 0 ? null : Known[server] = ChooseCharacterType(command.Result);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <param name="output">第一行是现在的编码，后面每行一个可用的语言设置。</param>
    internal static string? ChooseCharacterType(string output)
    {
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || IsUtf8(lines[0])) return null;
        string[] names = [.. lines[1..].Where(name => name.IndexOf('.') is > 0 and var dot && IsUtf8(name[(dot + 1)..]))];
        string? chosen = names.FirstOrDefault(name => name.StartsWith("en_US.", StringComparison.Ordinal))
            ?? names.FirstOrDefault(name => name.StartsWith("C.", StringComparison.Ordinal))
            ?? names.FirstOrDefault();
        // Linux 列出来的是 utf8，两种写法系统都认，但有的程序只认 UTF-8
        return chosen is null ? null : chosen[..chosen.IndexOf('.')] + ".UTF-8";

        static bool IsUtf8(string charset) => charset.Equals("UTF-8", StringComparison.OrdinalIgnoreCase) || charset.Equals("utf8", StringComparison.OrdinalIgnoreCase);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Session")]
    [return: UnsafeAccessorType(Session)]
    static extern object GetSession(BaseClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern ShellStream Create([UnsafeAccessorType(Session)] object session, int bufferSize, bool noTerminal);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Open")]
    static extern void OpenChannel([UnsafeAccessorType(Channel)] object channel);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SendEnvironmentVariableRequest")]
    static extern bool SetEnvironment([UnsafeAccessorType(Channel)] object channel, string name, string value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SendPseudoTerminalRequest")]
    static extern bool RequestTerminal([UnsafeAccessorType(Channel)] object channel, string name, uint columns, uint rows, uint width, uint height, IDictionary<TerminalModes, uint>? modes);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SendShellRequest")]
    static extern bool RequestShell([UnsafeAccessorType(Channel)] object channel);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_LocalChannelNumber")]
    static extern uint LocalNumber([UnsafeAccessorType(BaseChannel)] object channel);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_RemoteChannelNumber")]
    static extern uint RemoteNumber([UnsafeAccessorType(BaseChannel)] object channel);
}
