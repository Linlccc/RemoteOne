using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RemoteOne.Core;
using RemoteOne.Core.Rdp;

namespace RemoteOne.Tests;

/// <summary>
/// 连接真实的 RDP 服务，设置了 REMOTEONE_RDP_SERVER 才运行。CI 里是临时启动的 xrdp：
/// 登录后桌面是纯红色，见 .github/workflows/ci.yml。
/// </summary>
public sealed class RdpServerTests : IDisposable
{
    sealed class ServerFactAttribute : FactAttribute
    {
        public ServerFactAttribute()
        {
            if (Server is null) Skip = "没有设置 REMOTEONE_RDP_SERVER";
        }
    }

    static readonly string? Server = Environment.GetEnvironmentVariable("REMOTEONE_RDP_SERVER");
    static readonly Credentials Login = new(
        Environment.GetEnvironmentVariable("REMOTEONE_RDP_USER") ?? "", Environment.GetEnvironmentVariable("REMOTEONE_RDP_PASSWORD") ?? "");

    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>转发到真实服务的端口，用来模拟网络中断。</summary>
    sealed class Proxy : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly List<TcpClient> _clients = [];

        public Proxy()
        {
            _listener.Start();
            _ = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        async Task AcceptAsync()
        {
            var target = IPEndPoint.Parse(Server!);
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
                var server = new TcpClient();
                lock (_clients) _clients.AddRange([client, server]);
                await server.ConnectAsync(target);
                _ = Pump(client, server);
                _ = Pump(server, client);
            }
        }

        static async Task Pump(TcpClient from, TcpClient to)
        {
            try { await from.GetStream().CopyToAsync(to.GetStream()); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally { to.Dispose(); }
        }

        public void Drop()
        {
            lock (_clients)
            {
                foreach (var client in _clients) client.Dispose();
                _clients.Clear();
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            Drop();
        }
    }

    sealed class Running : IAsyncDisposable
    {
        readonly CancellationTokenSource _stop = new();

        public Running(int port, string directory, string userSuffix = "", ConnectionProfile? profile = null)
        {
            var trust = new CertificateTrustStore(Path.Combine(directory, "certs.json"));
            Session = new RdpSession((profile ?? new()) with { Host = "127.0.0.1", Port = port }, Login with { Username = Login.Username + userSuffix },
                1024, 768, new ServerIdentity(trust, _ => Task.FromResult(true)));
            Completion = Session.RunAsync(_stop.Token);
        }

        public RdpSession Session { get; }
        public Task Completion { get; }

        public T Read<T>(Func<RemoteFramebuffer, T> read)
        {
            lock (Session.Framebuffer.Gate) return read(Session.Framebuffer);
        }

        public async Task Until(Func<RemoteFramebuffer, bool> condition, string what)
        {
            var watch = Stopwatch.StartNew();
            while (!Read(condition))
            {
                if (Completion.IsCompleted) await Completion;
                Assert.False(Completion.IsCompleted, "会话提前结束，等待：" + what);
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"等待超时：{what}，画面 {Read(f => $"{f.Width}×{f.Height}，中心 {Pixel(f, f.Width / 2, f.Height / 2)}")}");
                await Task.Delay(50);
            }
        }

        /// <summary>密码随连接发送，应直接登录到桌面。</summary>
        public Task Desktop() => Until(IsRed, "红色桌面");

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    static (byte R, byte G, byte B) Pixel(RemoteFramebuffer f, int x, int y) =>
        f.Width == 0 ? default : (f.Pixels[y * f.Stride + x * 4], f.Pixels[y * f.Stride + x * 4 + 1], f.Pixels[y * f.Stride + x * 4 + 2]);

    static bool IsRed(RemoteFramebuffer f) =>
        f.Width > 0 && Pixel(f, f.Width - 5, f.Height - 5) is { R: > 200, G: < 50, B: < 50 } && Pixel(f, f.Width / 2, f.Height - 5) is { R: > 200, G: < 50, B: < 50 };

    [ServerFact]
    public async Task Logs_in_and_resizes_the_desktop()
    {
        using var proxy = new Proxy();
        await using var running = new Running(proxy.Port, _directory);
        await running.Desktop();
        Assert.Equal((1024, 768), running.Read(f => (f.Width, f.Height)));
        running.Session.RequestResize(1280, 800, 1);
        await running.Until(f => (f.Width, f.Height) == (1280, 800) && IsRed(f), "改成 1280×800");
    }

    [ServerFact]
    public async Task Keeps_a_fixed_size_with_every_option_on()
    {
        using var proxy = new Proxy();
        await using var running = new Running(proxy.Port, _directory,
            profile: new()
            {
                DesktopWidth = 1280, DesktopHeight = 720, DesktopScale = 150, LowBandwidth = true, UseMicrophone = true, TransferFiles = true, SharedFolder = _directory, KeyboardLayout = 0x409, Quality = PictureQuality.Fast,
            });
        running.Session.RequestResize(1600, 900, 1);
        await running.Desktop();
        await Task.Delay(1000); // 超过合并改尺寸请求的时间
        Assert.Equal((1280, 720), running.Read(f => (f.Width, f.Height)));
    }

    [ServerFact]
    public async Task Reconnects_after_the_network_drops()
    {
        using var proxy = new Proxy();
        await using (var first = new Running(proxy.Port, _directory))
        {
            await first.Desktop();
            proxy.Drop();
            await Assert.ThrowsAsync<RemoteSessionException>(() => first.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        await using var second = new Running(proxy.Port, _directory);
        await second.Desktop();
    }

    [ServerFact]
    public async Task Two_sessions_run_side_by_side()
    {
        using var proxy = new Proxy();
        await using var first = new Running(proxy.Port, _directory);
        await using var second = new Running(proxy.Port, _directory, "2"); // 同一个账号再登录会顶掉前一个
        await Task.WhenAll(first.Desktop(), second.Desktop());
        Assert.False(first.Completion.IsCompleted || second.Completion.IsCompleted);
    }
}
