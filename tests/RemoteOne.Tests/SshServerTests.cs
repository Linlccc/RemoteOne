using System.Diagnostics;
using System.Text;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne.Tests;

/// <summary>用密码登录系统的 sshd，设置了 REMOTEONE_SSH_PASSWORD 才运行，见 .github/workflows/ci.yml。</summary>
public sealed class SshServerTests : IDisposable
{
    sealed class ServerTheoryAttribute : TheoryAttribute
    {
        public ServerTheoryAttribute()
        {
            if (Password is null) Skip = "没有设置 REMOTEONE_SSH_PASSWORD";
        }
    }

    static readonly string? Password = Environment.GetEnvironmentVariable("REMOTEONE_SSH_PASSWORD");
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    SshSession Create(int port, string password) => new(new SshTarget("127.0.0.1", port, new("sshtest", password)),
        new(new(Path.Combine(_directory, "trust.json")), _ => Task.FromResult(true)));

    /// <summary>2201 只开“password”，2202 只开“keyboard-interactive”。</summary>
    [ServerTheory]
    [InlineData(2201)]
    [InlineData(2202)]
    public async Task Logs_in_with_a_password(int port)
    {
        var error = await Assert.ThrowsAsync<RemoteSessionException>(() => Create(port, "wrong").RunAsync(default));
        Assert.Equal("登录失败：用户名或密码不对", error.Message);

        var session = Create(port, Password!);
        var run = session.RunAsync(default);
        var output = new StringBuilder();
        var watch = Stopwatch.StartNew();
        bool sent = false;
        while (!output.ToString().Contains("sshtest-42"))
        {
            while (session.TryRead(out byte[] chunk)) output.Append(Encoding.UTF8.GetString(chunk));
            if (!sent && output.Length > 0)
            {
                session.Write("echo $(whoami)-$((40+2))\r"u8.ToArray());
                sent = true;
            }
            if (run.IsCompleted) await run;
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "等待超时：" + output);
            await Task.Delay(20);
        }
        session.Write("exit\r"u8.ToArray());
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>网线被拔掉时两边都收不到断开的通知，要靠自己发现。2203 只给这里用。</summary>
    [ServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Notices_when_the_network_silently_disappears(bool typing)
    {
        var session = Create(2203, Password!);
        var run = session.RunAsync(default);
        var watch = Stopwatch.StartNew();
        while (!session.TryRead(out _))
        {
            if (run.IsCompleted) await run;
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "没有连上");
            await Task.Delay(20);
        }
        await Firewall("-I");
        try
        {
            if (typing) session.Write("echo\r"u8.ToArray());
            var error = await Assert.ThrowsAsync<RemoteSessionException>(() => run.WaitAsync(SshSocket.DeadAfter + TimeSpan.FromSeconds(25)));
            Assert.True(error.IsNetworkFailure);
        }
        finally { await Firewall("-D"); }

        static async Task Firewall(string action)
        {
            using var process = Process.Start("sudo", ["iptables", action, "INPUT", "-p", "tcp", "-m", "multiport", "--ports", "2203", "-j", "DROP"]);
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
    }
}
