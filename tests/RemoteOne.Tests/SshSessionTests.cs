using System.Diagnostics;
using System.Text;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne.Tests;

public sealed class SshSessionTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;
    readonly List<CertificatePrompt> _prompts = [];
    readonly StringBuilder _output = new();
    CertificateTrustStore Trust => new(Path.Combine(_directory, "trust.json"));

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    static SshTarget Target(LocalSshd server, string key = "ed25519", string passphrase = "") =>
        new("127.0.0.1", server.Port, new(Environment.UserName, passphrase, KeyFile: server.PathOf(key)));

    SshSession Create(LocalSshd server, string key = "ed25519", string passphrase = "", bool accept = true) =>
        new(Target(server, key, passphrase),
            new(Trust, prompt => { _prompts.Add(prompt); return Task.FromResult(accept); }));

    async Task Until(SshSession session, Task run, string text)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            while (session.TryRead(out byte[] output)) _output.Append(Encoding.UTF8.GetString(output));
            if (_output.ToString().Contains(text)) return;
            if (run.IsCompleted) await run;
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"没有等到“{text}”：{_output}");
            await Task.Delay(10);
        }
    }

    static void Type(SshSession session, string line) => session.Write(Encoding.UTF8.GetBytes(line + "\r"));

    [SshdFact]
    public async Task Confirms_the_host_key_once_and_runs_a_shell()
    {
        using var server = new LocalSshd();
        for (int i = 0; i < 2; i++)
        {
            _output.Clear();
            var session = Create(server);
            session.Resize(101, 33);
            var run = session.RunAsync(default);
            await Until(session, run, "ready> ");
            Type(session, "stty size");
            await Until(session, run, "33 101");
            session.Resize(70, 20);
            Type(session, "stty size; echo 中文$((40+2))");
            await Until(session, run, "20 70");
            await Until(session, run, "中文42");
            Type(session, "exit");
            await run.WaitAsync(TimeSpan.FromSeconds(10)); // 远端正常退出不算错误
        }
        var prompt = Assert.Single(_prompts);
        Assert.Equal(server.Fingerprint, prompt.Fingerprint);
        Assert.True(prompt is { Kind: IdentityKind.SshKey, Changed: false });
    }

    [SshdFact]
    public async Task A_rejected_or_changed_host_key_stops_the_login()
    {
        using var server = new LocalSshd();
        await Assert.ThrowsAsync<RemoteSessionException>(() => Create(server, accept: false).RunAsync(default));
        Assert.Null(Trust.Find(CertificateTrustStore.SshEndpoint("127.0.0.1", server.Port)));

        Trust.Trust(CertificateTrustStore.SshEndpoint("127.0.0.1", server.Port), "SHA256:other");
        await Assert.ThrowsAsync<RemoteSessionException>(() => Create(server, accept: false).RunAsync(default));
        Assert.Equal([false, true], _prompts.Select(p => p.Changed));
        Assert.DoesNotContain("Accepted", File.ReadAllText(server.PathOf("log")));
    }

    [SshdFact]
    public async Task Logs_in_with_each_kind_of_key()
    {
        using var server = new LocalSshd();
        foreach (var (key, passphrase) in new[] { ("rsa", ""), ("ecdsa", ""), ("locked", LocalSshd.Passphrase) })
        {
            _output.Clear();
            var session = Create(server, key, passphrase);
            using var stop = new CancellationTokenSource();
            var run = session.RunAsync(stop.Token);
            await Until(session, run, "ready> ");
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        var stranger = await Assert.ThrowsAsync<RemoteSessionException>(() => Create(server, "stranger").RunAsync(default));
        Assert.Contains("没有登记这个密钥", stranger.Message);
        Assert.False(stranger.IsNetworkFailure);
        var wrong = await Assert.ThrowsAsync<RemoteSessionException>(() => Create(server, "locked", "nope").RunAsync(default));
        Assert.Contains("口令不对", wrong.Message);
    }

    [SshdFact]
    public async Task A_password_is_refused_with_a_hint_when_only_keys_are_allowed()
    {
        using var server = new LocalSshd();
        var session = new SshSession(new("127.0.0.1", server.Port, new(Environment.UserName, "secret")), new(Trust, _ => Task.FromResult(true)));
        var error = await Assert.ThrowsAsync<RemoteSessionException>(() => session.RunAsync(default));
        Assert.Contains("请改用密钥", error.Message);
    }

    [SshdFact]
    public async Task A_dropped_connection_is_a_network_failure()
    {
        using var server = new LocalSshd();
        var session = Create(server);
        var run = session.RunAsync(default);
        await Until(session, run, "ready> ");
        server.DropConnections();
        var error = await Assert.ThrowsAsync<RemoteSessionException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(error.IsNetworkFailure);
    }

    [SshdFact]
    public async Task Output_waits_for_a_slow_reader_and_nothing_is_lost()
    {
        using var server = new LocalSshd();
        var session = Create(server);
        long arrived = 0;
        session.OutputArrived += () => Interlocked.Increment(ref arrived);
        var run = session.RunAsync(default);
        await Until(session, run, "ready> ");
        Type(session, "seq 1 900000; echo done$((1+1))"); // 约 7 MB
        long before;
        do { before = Volatile.Read(ref arrived); await Task.Delay(500); } while (Volatile.Read(ref arrived) != before); // 没人读就停住
        _output.Clear();
        int size = 0;
        while (session.TryRead(out byte[] chunk)) { size += chunk.Length; _output.Append(Encoding.ASCII.GetString(chunk)); if (size > 4 << 20) break; }
        await Until(session, run, "done2\r\n");
        var numbers = _output.ToString().Split("\r\n")
            .Select(l => l.TrimEnd('\r')) // 输出被堵住时，macOS 的终端驱动会多发一个 \r
            .Select(l => l[(l.LastIndexOf('\r') + 1)..]) // 新版 bash 会在第一行输出前关闭括号粘贴
            .Where(l => int.TryParse(l, out _)).Select(int.Parse).ToList();
        Assert.Equal(Enumerable.Range(1, 900_000), numbers);
        Type(session, "exit");
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task An_unreachable_server_is_a_network_failure()
    {
        using var closed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        closed.Start();
        int port = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var session = new SshSession(new("127.0.0.1", port, new("someone", "secret")), new(Trust, _ => Task.FromResult(true)));
        Assert.True((await Assert.ThrowsAsync<RemoteSessionException>(() => session.RunAsync(default))).IsNetworkFailure);
    }

    [Fact]
    public void Key_files_are_found_and_problems_are_explained()
    {
        foreach (var name in new[] { "id_a", "id_a.pub", "alone.pub", "config" }) File.WriteAllText(Path.Combine(_directory, name), "ssh-ed25519 AAAA");
        Assert.EndsWith("id_a", Assert.Single(SshKeyFile.Find(_directory)));
        Assert.Empty(SshKeyFile.Find(Path.Combine(_directory, "missing")));
        Assert.Contains("是公钥", Assert.Throws<RemoteSessionException>(() => SshKeyFile.Open(Path.Combine(_directory, "id_a.pub"), "")).Message);
        Assert.Contains("文件不存在", Assert.Throws<RemoteSessionException>(() => SshKeyFile.Open(Path.Combine(_directory, "missing"), "")).Message);
        File.WriteAllText(Path.Combine(_directory, "junk"), "hello");
        Assert.Contains("不是能用的私钥", Assert.Throws<RemoteSessionException>(() => SshKeyFile.Open(Path.Combine(_directory, "junk"), "")).Message);
        Assert.Equal(Path.Combine(SshKeyFile.DefaultDirectory, "id_a"), Path.GetFullPath(SshKeyFile.Expand("~/.ssh/id_a")));
    }

    [Fact]
    public void Imported_key_paths_cannot_point_to_the_network()
    {
        ExportPackage Package(string path) => new()
        {
            Connections = [new() { Protocol = RemoteProtocol.Ssh, Host = "a", Port = 22, KeyFile = path }],
            Credentials = [new() { Username = "u", KeyFile = path }],
        };
        foreach (var (path, expected) in new[] { ("~/.ssh/id_a", "~/.ssh/id_a"), (@"\\evil\share\key", ""), ("//evil/share/key", ""), (@" \\evil\share\key", "") })
        {
            var read = ConnectionFiles.Read("a.json", ConnectionFiles.ToJson(Package(path)));
            Assert.Equal((expected, expected), (read.Connections[0].KeyFile, read.Credentials[0].KeyFile));
        }
    }
}
