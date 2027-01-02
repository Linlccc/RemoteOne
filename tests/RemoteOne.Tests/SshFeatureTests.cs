using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne.Tests;

/// <summary>跳板机、ssh-agent、端口转发和文件传输，都用真实的 sshd。</summary>
public sealed class SshFeatureTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;
    readonly CancellationTokenSource _stop = new();
    readonly List<CertificatePrompt> _prompts = [];
    readonly StringBuilder _output = new();
    readonly ServerIdentity _identity;

    public SshFeatureTests() => _identity = new(new(Path.Combine(_directory, "trust.json")), p => { _prompts.Add(p); return Task.FromResult(true); });

    public void Dispose()
    {
        _stop.Cancel();
        Directory.Delete(_directory, recursive: true);
    }

    static SshTarget Target(LocalSshd server, SshTarget? jump = null, string? keyFile = null) =>
        new("127.0.0.1", server.Port, new(Environment.UserName, "", KeyFile: keyFile ?? server.PathOf("ed25519")), jump);

    async Task<Task> Start(SshSession session)
    {
        var run = session.RunAsync(_stop.Token);
        await Until(session, run, "ready> ");
        return run;
    }

    async Task Until(SshSession session, Task run, string text)
    {
        var watch = Stopwatch.StartNew();
        while (!_output.ToString().Contains(text))
        {
            while (session.TryRead(out byte[] output)) _output.Append(Encoding.UTF8.GetString(output));
            if (run.IsCompleted) await run;
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"没有等到“{text}”：{_output}");
            await Task.Delay(10);
        }
    }

    // ---------------------------------------------------------------- 跳板机

    [SshdFact]
    public async Task Goes_through_jump_hosts_and_checks_every_host_key()
    {
        using LocalSshd first = new(), second = new(), last = new();
        var session = new SshSession(Target(last, Target(second, Target(first))), _identity);
        var run = await Start(session);
        Assert.Equal([first.Fingerprint, second.Fingerprint, last.Fingerprint], _prompts.Select(p => p.Fingerprint));
        Assert.Equal([$"127.0.0.1:{first.Port}", $"127.0.0.1:{second.Port}", $"127.0.0.1:{last.Port}"], _prompts.Select(p => p.Endpoint));
        using (var files = await session.OpenFilesAsync(default)) Assert.NotEmpty(await files.ListAsync(files.Home));

        first.DropConnections();
        Assert.True((await Assert.ThrowsAsync<RemoteSessionException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)))).IsNetworkFailure);
    }

    [SshdFact]
    public async Task Says_which_hop_failed()
    {
        using LocalSshd jump = new(), last = new();
        var wrongKey = await Assert.ThrowsAsync<RemoteSessionException>(() =>
            new SshSession(Target(last, Target(jump, keyFile: jump.PathOf("stranger"))), _identity).RunAsync(default));
        Assert.StartsWith("跳板机 127.0.0.1：登录失败", wrongKey.Message);
        Assert.False(wrongKey.IsNetworkFailure);

        var unreachable = await Assert.ThrowsAsync<RemoteSessionException>(() =>
            new SshSession(new("127.0.0.1", FreePort(), new("someone", "secret"), Target(jump)), _identity).RunAsync(default));
        Assert.StartsWith("跳板机连不上", unreachable.Message);
        Assert.True(unreachable.IsNetworkFailure);
    }

    // ---------------------------------------------------------------- ssh-agent

    [SshdFact]
    public async Task Logs_in_with_keys_from_an_agent()
    {
        using var server = new LocalSshd();
        string socket = Path.Combine(_directory, "agent");
        using var agent = Process.Start(new ProcessStartInfo("ssh-agent", ["-D", "-a", socket]) { RedirectStandardOutput = true })!;
        try
        {
            while (!File.Exists(socket)) await Task.Delay(20);
            string keyFile = SshAgent.KeyFile + ":" + socket;
            var empty = await Assert.ThrowsAsync<RemoteSessionException>(() => new SshSession(Target(server, keyFile: keyFile), _identity).RunAsync(default));
            Assert.Contains("没有密钥", empty.Message);

            foreach (string key in new[] { "rsa", "ecdsa", "ed25519" })
            {
                Add("-D");
                Add(server.PathOf("stranger")); // 不认识的密钥排在前面也要继续试
                Add(server.PathOf(key));
                _output.Clear();
                var session = new SshSession(Target(server, keyFile: keyFile), _identity);
                var run = await Start(session);
                session.Write("exit\r"u8.ToArray());
                await run.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally { agent.Kill(); }
        var gone = await Assert.ThrowsAsync<RemoteSessionException>(() => new SshSession(Target(server, keyFile: SshAgent.KeyFile + ":" + socket + "x"), _identity).RunAsync(default));
        Assert.Contains("无法使用 ssh-agent", gone.Message);

        void Add(string argument)
        {
            using var add = Process.Start(new ProcessStartInfo("ssh-add", ["-q", argument]) { Environment = { ["SSH_AUTH_SOCK"] = socket } })!;
            add.WaitForExit();
            Assert.Equal(0, add.ExitCode);
        }
    }

    [SshdFact]
    public async Task Programs_on_the_server_can_use_the_forwarded_agent()
    {
        using LocalSshd server = new(), next = new();
        string socket = Path.Combine(_directory, "agent");
        using var agent = Process.Start(new ProcessStartInfo("ssh-agent", ["-D", "-a", socket]) { RedirectStandardOutput = true })!;
        try
        {
            while (!File.Exists(socket)) await Task.Delay(20);
            foreach (string key in new[] { "ed25519", "rsa" })
                using (var add = Process.Start(new ProcessStartInfo("ssh-add", ["-q", next.PathOf(key)]) { Environment = { ["SSH_AUTH_SOCK"] = socket } })!) add.WaitForExit();
            File.AppendAllText(server.PathOf("authorized"), File.ReadAllText(next.PathOf("ed25519.pub")));

            var session = new SshSession(Target(server, keyFile: SshAgent.KeyFile + ":" + socket), _identity, forwardAgent: true);
            var run = await Start(session);
            Assert.DoesNotContain("代理转发没有打开", _output.ToString());
            await Run("ssh-add -l | grep -c SHA256; echo lis'ted'", "listed", "2\r\n");
            // 从这台再登录下一台，用的是本机的密钥
            await Run($"ssh -F none -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -p {next.Port} {Environment.UserName}@127.0.0.1 'echo from-ne\"\"xt'", "from-next", "");
            await Run("ssh-add -D; echo ref'used'", "refused", "");
            await Run("ssh-add -l | grep -c SHA256; echo st'ill'", "still", "2\r\n"); // 服务器删不掉本机的密钥
            session.Write("exit\r"u8.ToArray());
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            // 没要求转发时，服务器上用不了
            _output.Clear();
            session = new SshSession(Target(server, keyFile: SshAgent.KeyFile + ":" + socket), _identity);
            run = await Start(session);
            await Run("echo \"[$SSH_AUTH_SOCK]\"; echo do'ne'", "done", "[]");

            async Task Run(string command, string end, string expected)
            {
                _output.Clear();
                session.Write(Encoding.UTF8.GetBytes(command + "\r"));
                await Until(session, run, end);
                Assert.Contains(expected, _output.ToString());
            }
        }
        finally { agent.Kill(); }
    }

    [SshdFact]
    public async Task Says_why_the_agent_is_not_forwarded()
    {
        using var server = new LocalSshd(allowsAgent: false);
        string socket = Path.Combine(_directory, "agent");
        using var agent = Process.Start(new ProcessStartInfo("ssh-agent", ["-D", "-a", socket]) { RedirectStandardOutput = true })!;
        try
        {
            while (!File.Exists(socket)) await Task.Delay(20);
            using (var add = Process.Start(new ProcessStartInfo("ssh-add", ["-q", server.PathOf("ed25519")]) { Environment = { ["SSH_AUTH_SOCK"] = socket } })!) add.WaitForExit();
            await Start(new SshSession(Target(server, keyFile: SshAgent.KeyFile + ":" + socket), _identity, forwardAgent: true));
            Assert.Contains("代理转发没有打开：服务器不允许", _output.ToString());
        }
        finally { agent.Kill(); }
    }

    // ---------------------------------------------------------------- 端口转发

    static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>把收到的内容原样送回。</summary>
    static TcpListener Echo()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync();
                _ = client.GetStream().CopyToAsync(client.GetStream());
            }
        });
        return listener;
    }

    static async Task AssertEchoes(int port, byte[]? greeting = null, int answer = 0)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        stream.ReadTimeout = 5000;
        byte[] buffer = new byte[64];
        if (greeting is not null)
        {
            await stream.WriteAsync(new byte[] { 5, 1, 0 });
            await stream.ReadExactlyAsync(buffer.AsMemory(0, 2));
            await stream.WriteAsync(greeting);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, answer));
            Assert.Equal(0, buffer[1]);
        }
        await stream.WriteAsync("hello"u8.ToArray());
        await stream.ReadExactlyAsync(buffer.AsMemory(0, 5)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("hello", Encoding.ASCII.GetString(buffer, 0, 5));
    }

    [SshdFact]
    public async Task Forwards_ports_and_explains_the_ones_that_fail()
    {
        using var server = new LocalSshd();
        using var echo = Echo();
        int target = ((IPEndPoint)echo.LocalEndpoint).Port, local = FreePort(), remote = FreePort(), socks = FreePort();
        var session = new SshSession(Target(server), _identity,
        [
            new(PortForwardKind.Local, target, "127.0.0.1", target), // 已被占用
            new(PortForwardKind.Local, local, "127.0.0.1", target),
            new(PortForwardKind.Remote, remote, "127.0.0.1", target),
            new(PortForwardKind.Dynamic, socks),
        ]);
        var run = await Start(session);
        Assert.Contains("端口已被占用", _output.ToString());
        await AssertEchoes(local);
        await AssertEchoes(remote);
        await AssertEchoes(socks, [5, 1, 0, 1, 127, 0, 0, 1, (byte)(target >> 8), (byte)target], 10);

        session.Write("exit\r"u8.ToArray());
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<SocketException>(() => AssertEchoes(local)); // 断开后不再监听
    }

    // ---------------------------------------------------------------- 文件

    [SshdFact]
    public async Task Transfers_files_and_folders_both_ways()
    {
        using var server = new LocalSshd();
        var session = new SshSession(Target(server), _identity);
        await Assert.ThrowsAsync<RemoteSessionException>(() => session.OpenFilesAsync(default));
        await Start(session);
        using var files = await session.OpenFilesAsync(default);

        string source = Path.Combine(_directory, "资料"), sub = Path.Combine(source, "子目录"), saved = Path.Combine(_directory, "saved");
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(saved);
        byte[] big = new byte[20_000_000];
        new Random(1).NextBytes(big);
        File.WriteAllBytes(Path.Combine(source, "big.bin"), big);
        File.WriteAllText(Path.Combine(sub, "空 格.txt"), "hello");
        File.WriteAllText(Path.Combine(source, "empty"), "");

        long sent = 0, received = 0;
        await files.CreateDirectoryAsync(SshFiles.Combine(files.Home, "remote"));
        string remote = SshFiles.Combine(files.Home, "remote");
        await files.UploadAsync(source, SshFiles.Combine(remote, "资料"), n => Interlocked.Add(ref sent, n), default);
        Assert.Equal(big.Length + 5, sent);
        Assert.Equal(sent, SshFiles.LocalSize(source));

        // 指向外面的链接：删除目录时不能跟着走
        string outside = Path.Combine(server.PathOf("outside"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep"), "");
        Directory.CreateSymbolicLink(Path.Combine(server.PathOf("remote"), "资料", "link"), outside);

        File.CreateSymbolicLink(Path.Combine(server.PathOf("remote"), "资料", "broken"), outside + "/none");
        using (var fifo = Process.Start("mkfifo", [Path.Combine(server.PathOf("remote"), "资料", "pipe")])) fifo.WaitForExit(); // 去读它会一直等下去

        var folder = Assert.Single(await files.ListAsync(remote));
        Assert.True(folder is { Name: "资料", IsDirectory: true });
        var inside = await files.ListAsync(folder.Path);
        Assert.Equal(["link", "子目录", "big.bin", "broken", "empty", "pipe"], inside.OrderBy(f => f.Name, StringComparer.Ordinal).OrderByDescending(f => f.IsDirectory).Select(f => f.Name));
        Assert.True(inside.Single(f => f.Name == "link") is { IsDirectory: true, IsLink: true });

        for (int i = 0; i < 2; i++) await files.DownloadAsync(folder, saved, n => Interlocked.Add(ref received, n), default);
        Assert.Equal(sent * 2, received);
        Assert.Equal(["资料", "资料 (2)"], Directory.GetFileSystemEntries(saved).Select(Path.GetFileName).Order());
        Assert.Equal(big, File.ReadAllBytes(Path.Combine(saved, "资料", "big.bin")));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(saved, "资料 (2)", "子目录", "空 格.txt")));
        Assert.Empty(Directory.GetFiles(saved, "*.part", SearchOption.AllDirectories));

        await files.RenameAsync(inside.Single(f => f.Name == "empty"), SshFiles.Combine(folder.Path, "renamed"));
        Assert.Contains("同名", (await Assert.ThrowsAsync<RemoteSessionException>(() =>
            files.RenameAsync(inside.Single(f => f.Name == "link"), SshFiles.Combine(folder.Path, "big.bin")))).Message);
        await files.RenameAsync(inside.Single(f => f.Name == "link"), SshFiles.Combine(folder.Path, "link2")); // 改的是链接自己的名字
        Assert.True(Directory.Exists(outside));
        await files.DeleteAsync(folder);
        Assert.Empty(await files.ListAsync(remote));
        Assert.True(File.Exists(Path.Combine(outside, "keep")));
        Assert.Contains("不存在", (await Assert.ThrowsAsync<RemoteSessionException>(() => files.ListAsync(remote + "/none"))).Message);
    }

    [SshdFact]
    public async Task Refreshing_does_not_undo_a_folder_change()
    {
        using var server = new LocalSshd();
        Directory.CreateDirectory(server.PathOf("sub"));
        var session = new SshSession(Target(server), _identity);
        await Start(session);
        using var browser = new FileBrowser(session.OpenFilesAsync, action => action());
        browser.Open(server.PathOf("sub"));
        await Idle();
        string sub = browser.Path;
        Assert.EndsWith("/sub", sub);

        browser.Up();
        browser.Refresh(); // 例如上传刚好在这时结束
        await Idle();
        Assert.Equal(SshFiles.Parent(sub), browser.Path);

        async Task Idle()
        {
            for (var watch = Stopwatch.StartNew(); browser.IsBusy; await Task.Delay(10))
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), "文件夹没有打开");
        }
    }

    [SshdFact]
    public async Task Moves_copies_and_streams_files()
    {
        using LocalSshd server = new(), other = new();
        SshSession session = new(Target(server), _identity), second = new(Target(other), _identity);
        await Start(session);
        _output.Clear();
        await Start(second);
        using SshFiles files = await session.OpenFilesAsync(default), others = await second.OpenFilesAsync(default);

        Directory.CreateDirectory(server.PathOf("a/b"));
        byte[] big = new byte[9_000_000];
        new Random(2).NextBytes(big);
        File.WriteAllBytes(server.PathOf("a/b/big.bin"), big);
        File.WriteAllText(server.PathOf("a/x.txt"), "x");
        await files.MoveAsync(SshFiles.Combine(files.Home, "a/x.txt"), SshFiles.Combine(files.Home, "a/b/x.txt"));
        Assert.Equal("x", File.ReadAllText(server.PathOf("a/b/x.txt")));
        await Assert.ThrowsAsync<RemoteSessionException>(() => files.MoveAsync(SshFiles.Combine(files.Home, "a/b/x.txt"), SshFiles.Combine(files.Home, "a/b/big.bin")));
        Assert.Equal(big.Length, new FileInfo(server.PathOf("a/b/big.bin")).Length);

        var folder = (await files.ListAsync(files.Home)).Single(f => f.Name == "a");
        long copied = 0;
        await files.CopyToAsync(folder, others, SshFiles.Combine(others.Home, "复制"), n => Interlocked.Add(ref copied, n), default);
        Assert.Equal(big, File.ReadAllBytes(other.PathOf("复制/b/big.bin")));
        Assert.Equal(big.Length + 1, copied);

        var tree = await files.ListTreeAsync(folder, default);
        Assert.Equal(["a", "a/b", "a/b/big.bin", "a/b/x.txt"], tree.Select(f => f.LocalPath).Order(StringComparer.Ordinal));
        using (var stream = files.OpenRead(tree.Single(f => f.LocalPath == "a/b/big.bin").File, default))
        using (var read = new MemoryStream())
        {
            await stream.CopyToAsync(read);
            Assert.Equal(big, read.ToArray());
        }
        using (var stream = files.OpenRead(tree[0].File with { Path = files.Home + "/none", IsDirectory = false }, default))
            Assert.ThrowsAny<IOException>(() => stream.CopyTo(Stream.Null));
        // 不读完就放弃，之后连接照常能用
        files.OpenRead(tree.Single(f => f.LocalPath == "a/b/big.bin").File, default).Dispose();
        Assert.NotEmpty(await files.ListAsync(files.Home));
    }

    [SshdFact]
    public async Task Chinese_names_are_shown_when_the_server_sets_no_language()
    {
        using var server = new LocalSshd(setsLanguage: false);
        Directory.CreateDirectory(server.PathOf("中文/未命名文件夹"));
        var session = new SshSession(Target(server), _identity);
        var run = await Start(session);
        // Ubuntu 26.04 的 ls 换成了 uutils，它不看 LC_CTYPE，所以用一起装着的 GNU 版
        session.Write("cd 中文; $(command -v gnuls || echo ls); locale charmap\n"u8.ToArray());
        await Until(session, run, "UTF-8");
        await Until(session, run, "未命名文件夹");
        Assert.EndsWith("/中文", await session.GetDirectoryAsync());
    }

    [Theory]
    [InlineData("UTF-8\nC\nen_US.UTF-8\n", null)]
    [InlineData("US-ASCII\nC\nC.UTF-8\nen_US.ISO8859-1\nen_US.UTF-8\nzh_CN.UTF-8\n", "en_US.UTF-8")]
    [InlineData("ANSI_X3.4-1968\nC\nC.utf8\nPOSIX\n", "C.UTF-8")]
    [InlineData("ANSI_X3.4-1968\nC\nzh_CN.gbk\nzh_CN.utf8\n", "zh_CN.UTF-8")]
    [InlineData("ANSI_X3.4-1968\nC\nPOSIX\n", null)]
    [InlineData("", null)]
    public void Picks_a_language_setting_the_server_has(string output, string? expected) => Assert.Equal(expected, SshShell.ChooseCharacterType(output));

    [SshdFact]
    public async Task Finds_the_folder_the_shell_is_in()
    {
        using var server = new LocalSshd();
        Directory.CreateDirectory(server.PathOf("深 一层"));
        var session = new SshSession(Target(server), _identity);
        var run = await Start(session);
        string home = (await session.GetDirectoryAsync())!;
        Assert.EndsWith(Path.GetFileName(server.PathOf("").TrimEnd('/')), home);
        session.Write("cd '深 一层'; echo mov''ed\n"u8.ToArray());
        await Until(session, run, "moved");
        Assert.Equal(home + "/深 一层", await session.GetDirectoryAsync());
    }

    [Theory]
    [InlineData("/a/b.txt", "/a/b.txt")]
    [InlineData("/a b", "'/a b'")]
    [InlineData("/it's", @"'/it'\''s'")]
    public void Quotes_paths_for_the_shell(string path, string quoted) => Assert.Equal(quoted, SshFiles.Quote(path));

    [Fact]
    public void Picks_free_names()
    {
        HashSet<string> taken = ["a.txt", "a (2).txt", "b"];
        Assert.Equal("a (3).txt", SshFiles.UniqueName("a.txt", taken.Contains));
        Assert.Equal("b (2)", SshFiles.UniqueName("b", taken.Contains));
        Assert.Equal("c", SshFiles.UniqueName("c", taken.Contains));
    }

    [SshdFact]
    public async Task The_system_watches_for_a_dead_connection()
    {
        using var server = new LocalSshd();
        using var route = new SshRoute(Target(server), _identity);
        using var client = await route.ConnectAsync(info => new Renci.SshNet.SshClient(info), null, default);
        var socket = SshSocket.Find(client); // 靠 SSH.NET 的内部字段取得，升级后要保证还在
        Assert.NotNull(socket);
        Assert.NotEqual(0, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        Assert.Equal(15, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
        byte[] limit = new byte[4];
        if (OperatingSystem.IsMacOS()) { socket.GetRawSocketOption(6, 0x80, limit); Assert.Equal(30, BitConverter.ToInt32(limit)); }
        if (OperatingSystem.IsLinux()) { socket.GetRawSocketOption(6, 18, limit); Assert.Equal(30_000, BitConverter.ToInt32(limit)); }
    }

    [SshdFact]
    public async Task Cancelled_transfers_leave_no_partial_files()
    {
        using var server = new LocalSshd();
        var session = new SshSession(Target(server), _identity);
        await Start(session);
        using var files = await session.OpenFilesAsync(default);
        string big = Path.Combine(_directory, "big"), saved = Path.Combine(_directory, "saved");
        Directory.CreateDirectory(saved);
        using (var f = File.Create(big)) f.SetLength(300_000_000);

        using var up = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.UploadAsync(big, SshFiles.Combine(files.Home, "big"), _ => up.Cancel(), up.Token));
        Assert.False(await files.ExistsAsync(SshFiles.Combine(files.Home, "big")));

        File.Move(big, server.PathOf("huge"));
        var huge = (await files.ListAsync(files.Home)).Single(f => f.Name == "huge");
        using var down = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.DownloadAsync(huge, saved, _ => down.Cancel(), down.Token));
        Assert.Empty(Directory.GetFileSystemEntries(saved));
        Assert.NotEmpty(await files.ListAsync(files.Home)); // 取消后还能继续用

        server.DropConnections();
        Assert.True((await Assert.ThrowsAsync<RemoteSessionException>(() => files.ListAsync(files.Home))).IsNetworkFailure);
    }

    [Theory]
    [InlineData("../../evil", ".._.._evil")]
    [InlineData("..", "_")]
    [InlineData(@"a\b", "a_b")]
    [InlineData("正常.txt", "正常.txt")]
    public void Names_from_the_server_stay_inside_the_chosen_folder(string name, string expected) => Assert.Equal(expected, SshFiles.LocalName(name));

    [Fact]
    public void Imported_forwards_never_open_this_computer_to_the_server()
    {
        PortForward local = new(PortForwardKind.Local, 8080, "localhost", 80), dynamic = new(PortForwardKind.Dynamic, 1080);
        var package = new Package
        {
            Library = new()
            {
                Devices = [new() { Address = "a", Ssh = new() { Forwards = [local, dynamic, new(PortForwardKind.Remote, 9000, "localhost", 22), new(PortForwardKind.Local, 0, "", 0)] } }],
                Accounts = [new() { Username = "u", KeyFile = @"ssh-agent:\\evil\pipe\x" }],
            },
        };
        var read = Interchange.Read("a.json", Interchange.Write(package)).Library;
        Assert.Equal([local, dynamic], read.Devices.Single().Ssh!.Forwards);
        Assert.Equal("", read.Accounts.Single().KeyFile);
    }
}
