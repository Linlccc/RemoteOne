using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace RemoteOne.Tests;

/// <summary>系统里有 OpenSSH 服务端时才运行（macOS 自带，Linux 装了 openssh-server 就有）。</summary>
public sealed class SshdFactAttribute : FactAttribute
{
    public SshdFactAttribute()
    {
        if (!LocalSshd.IsAvailable) Skip = "没有可用的 /usr/sbin/sshd";
    }
}

/// <summary>以当前用户运行、只监听本机的 sshd，用临时生成的密钥登录。不读取用户的 shell 配置，也不写历史记录。</summary>
internal sealed class LocalSshd : IDisposable
{
    const string Program = "/usr/sbin/sshd";

    readonly string _directory = Directory.CreateTempSubdirectory("remoteone-sshd").FullName;
    readonly Process _process;

    public const string Passphrase = "open sesame";

    /// <summary>Linux 上缺少 /run/sshd 时 sshd 不肯启动，而建这个目录要管理员权限。</summary>
    public static bool IsAvailable => File.Exists(Program) && (OperatingSystem.IsMacOS() || Directory.Exists("/run/sshd"));

    public int Port { get; }

    /// <summary>ssh-keygen 显示的服务器指纹。</summary>
    public string Fingerprint { get; }

    /// <param name="setsLanguage">false 时像 macOS 自带的那样，登录后没有语言设置，但接受客户端传来的。</param>
    public LocalSshd(bool setsLanguage = true, bool allowsAgent = true)
    {
        NewKey("host", "ed25519");
        foreach (var (name, type) in new[] { ("ed25519", "ed25519"), ("rsa", "rsa"), ("ecdsa", "ecdsa") }) NewKey(name, type);
        NewKey("locked", "ed25519", Passphrase);
        NewKey("stranger", "ed25519");
        File.WriteAllLines(PathOf("authorized"), new[] { "ed25519", "rsa", "ecdsa", "locked" }.Select(n => File.ReadAllText(PathOf(n + ".pub")).Trim()));
        Fingerprint = Run("ssh-keygen", "-lf", PathOf("host.pub")).Split(' ')[1];

        File.WriteAllText(PathOf("shell.sh"), $"""
            #!/bin/bash
            export HOME='{_directory}' HISTFILE=/dev/null {(setsLanguage ? OperatingSystem.IsMacOS() ? "LC_ALL=en_US.UTF-8" : "LC_ALL=C.UTF-8" : "")} PS1='ready> ' BASH_SILENCE_DEPRECATION_WARNING=1
            cd "$HOME"
            [ -n "$SSH_ORIGINAL_COMMAND" ] && exec /bin/bash -c "$SSH_ORIGINAL_COMMAND"
            exec /bin/bash --noprofile --norc -i
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(PathOf("shell.sh"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        File.WriteAllText(PathOf("config"), $"""
            Port {Port}
            ListenAddress 127.0.0.1
            HostKey {PathOf("host")}
            AuthorizedKeysFile {PathOf("authorized")}
            PasswordAuthentication no
            KbdInteractiveAuthentication no
            UsePAM no
            StrictModes no
            PidFile none
            AcceptEnv LANG LC_*
            AllowAgentForwarding {(allowsAgent ? "yes" : "no")}
            ForceCommand {PathOf("shell.sh")}
            Subsystem sftp {(OperatingSystem.IsMacOS() ? "/usr/libexec/sftp-server" : "/usr/lib/openssh/sftp-server")}
            """);
        _process = Process.Start(new ProcessStartInfo(Program, ["-D", "-f", PathOf("config"), "-E", PathOf("log")]))!;
        for (int i = 0; ; i++)
        {
            try { using var client = new TcpClient("127.0.0.1", Port); return; }
            catch (SocketException) when (i < 100 && !_process.HasExited) { Thread.Sleep(50); }
            catch (SocketException e) { throw new InvalidOperationException("sshd 没有启动：" + File.ReadAllText(PathOf("log")), e); }
        }
    }

    public string PathOf(string name) => Path.Combine(_directory, name);

    /// <summary>杀掉已建立的连接，像网络中断那样；sshd 本身还在。</summary>
    public void DropConnections()
    {
        // 一条连接有不止一层进程，任何一层还在，连接就不会断
        List<string> all = [], level = Children(_process.Id.ToString());
        while (level.Count > 0)
        {
            all.AddRange(level);
            level = [.. level.SelectMany(Children)];
        }
        Run("kill", ["-KILL", .. all]);
    }

    public int ConnectionCount => Children(_process.Id.ToString()).Count;

    static List<string> Children(string parent) => [.. Run("pgrep", "-P", parent).Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    public void Dispose()
    {
        _process.Kill(entireProcessTree: true);
        _process.WaitForExit();
        _process.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    void NewKey(string name, string type, string passphrase = "") => Run("ssh-keygen", "-q", "-t", type, "-N", passphrase, "-C", "test", "-f", PathOf(name));

    static string Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }
}
