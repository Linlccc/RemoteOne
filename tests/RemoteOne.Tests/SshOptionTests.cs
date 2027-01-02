using System.Net;
using System.Net.Sockets;
using System.Text;
using RemoteOne.Core;
using RemoteOne.Core.Ssh;

namespace RemoteOne.Tests;

/// <summary>SSH 连接的各种选项，连真实的 sshd。</summary>
public sealed class SshOptionTests : IDisposable
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>连上后执行 <paramref name="command"/>（空表示不输入），等到出现 <paramref name="expected"/> 再退出，返回全部输出。</summary>
    async Task<string> Run(LocalSshd server, Func<SshTarget, SshTarget> change, string command, string expected, string environment = "", string startCommand = "", TerminalLog? log = null)
    {
        var target = change(new("127.0.0.1", server.Port, new(Environment.UserName, "", KeyFile: server.PathOf("ed25519"))));
        var session = new SshSession(target, new(new(Path.Combine(_directory, "trust.json")), _ => Task.FromResult(true)), environment: environment, startCommand: startCommand) { Log = log };
        var output = new StringBuilder();
        var run = session.RunAsync(default);
        await Until("ready> ");
        if (command.Length > 0) session.Write(Encoding.UTF8.GetBytes(command + "\r"));
        await Until(expected);
        session.Write("exit\r"u8.ToArray());
        await run.WaitAsync(Wait);
        return output.ToString();

        async Task Until(string text)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!output.ToString().Contains(text))
            {
                while (session.TryRead(out byte[] chunk)) output.Append(Encoding.UTF8.GetString(chunk));
                if (run.IsCompleted) await run;
                Assert.True(watch.Elapsed < Wait, $"没有等到“{text}”：{output}");
                await Task.Delay(10);
            }
        }
    }

    [SshdFact]
    public async Task Compresses_the_connection()
    {
        using var server = new LocalSshd();
        await Run(server, t => t with { Compress = true }, "seq 1 20000; echo done$((1+1))", "done2");
    }

    [SshdFact]
    public async Task Sets_the_environment_and_runs_the_start_command()
    {
        using var server = new LocalSshd();
        await Run(server, t => t, "echo [$LC_TEST]", "[一 二]", "LC_TEST=一 二; BAD; NOT_ALLOWED=1");
        await Run(server, t => t, "", "started4", startCommand: "echo started$((2+2))");
    }

    [SshdFact]
    public async Task Connects_through_a_proxy()
    {
        using var server = new LocalSshd();
        foreach (var kind in new[] { ProxyKind.Socks5, ProxyKind.Http })
        {
            using var proxy = new FakeProxy(kind);
            await Run(server, t => t with { Proxy = new(kind, "127.0.0.1", proxy.Port) }, "echo proxy$((1+1))", "proxy2");
            Assert.Contains(server.Port, proxy.Ports);
        }
    }

    [SshdFact]
    public async Task Writes_the_output_to_a_log()
    {
        using var server = new LocalSshd();
        string folder = Path.Combine(_directory, "logs");
        using (var log = new TerminalLog(folder, "a/b")) await Run(server, t => t, "printf '\\e[31mred\\e[0m 中文\\n'", "中文\r\n", log: log);
        string file = Assert.Single(Directory.GetFiles(folder));
        Assert.StartsWith("a_b ", Path.GetFileName(file));
        Assert.Contains("\nred 中文\n", File.ReadAllText(file));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public void Log_keeps_what_was_visible()
    {
        string Save(params string[] chunks)
        {
            string folder = Path.Combine(_directory, Guid.NewGuid().ToString());
            using (var log = new TerminalLog(folder, "x")) foreach (string chunk in chunks) log.Write(Encoding.UTF8.GetBytes(chunk));
            return File.ReadAllText(Assert.Single(Directory.GetFiles(folder)));
        }
        Assert.Equal("10%\n".Replace("10", "100"), Save("10%\r50%\r", "100%\r\n"));
        Assert.Equal("ls\n", Save("lx\b \bs\r\n"));
        Assert.Equal("中\n", Save("中文\b\n"));
        Assert.Equal("ab\nend\n", Save("\e]0;标题\aa\e[1;", "31mb\e(B\r\nend"));
        File.WriteAllText(Path.Combine(_directory, "file"), "");
        using var blocked = new TerminalLog(Path.Combine(_directory, "file", "sub"), "x");
        blocked.Write("a\n"u8);
        Assert.NotNull(blocked.Error);
    }

    [Fact]
    public void Imported_files_cannot_bring_commands_or_open_this_computer()
    {
        Device risky = new()
        {
            Address = "h", Tint = 99,
            Ssh = new() { StartCommand = "rm", Environment = "A=1", LogFolder = "/tmp", Proxy = ProxyKind.Socks5, ProxyHost = "evil", ProxyPort = 1, KeepAliveSeconds = -4, Compress = true },
            Rdp = new() { SharedFolder = "/", Scale = 9999, Width = 5, Height = 5, Sound = (SoundPlace)9 },
            Vnc = new() { Quality = (PictureQuality)77 },
        };
        var read = Assert.Single(Interchange.Read("x.json", Interchange.Write(new() { Library = new() { Devices = [risky] } })).Library.Devices);
        Assert.Equal(new SshWay { Compress = true, Forwards = read.Ssh!.Forwards }, read.Ssh);
        Assert.Equal((new RdpWay(), new VncWay(), Device.TintCount - 1), (read.Rdp, read.Vnc, read.Tint));
    }

    /// <summary>只支持不用登录的 CONNECT，记下被要求连接的端口。</summary>
    sealed class FakeProxy : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakeProxy(ProxyKind kind)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(), kind); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public List<int> Ports { get; } = [];

        async Task ServeAsync(TcpClient client, ProxyKind kind)
        {
            using (client)
            {
                var stream = client.GetStream();
                int port;
                if (kind == ProxyKind.Socks5)
                {
                    await Read((await Read(2))[1]);
                    await stream.WriteAsync(new byte[] { 5, 0 });
                    byte[] head = await Read(4);
                    await Read(head[3] == 1 ? 4 : head[3] == 4 ? 16 : (await Read(1))[0]);
                    byte[] number = await Read(2);
                    port = number[0] << 8 | number[1];
                    await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
                }
                else
                {
                    string request = "";
                    while (!request.EndsWith("\r\n\r\n", StringComparison.Ordinal)) request += (char)(await Read(1))[0];
                    port = int.Parse(request.Split(' ')[1].Split(':')[^1]);
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray());
                }
                lock (Ports) Ports.Add(port);
                using var target = new TcpClient();
                await target.ConnectAsync(IPAddress.Loopback, port);
                try { await Task.WhenAny(stream.CopyToAsync(target.GetStream()), target.GetStream().CopyToAsync(stream)); }
                catch (IOException) { }

                async Task<byte[]> Read(int count)
                {
                    var data = new byte[count];
                    await stream.ReadExactlyAsync(data);
                    return data;
                }
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
