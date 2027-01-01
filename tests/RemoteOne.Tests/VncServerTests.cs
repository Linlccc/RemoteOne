using System.Diagnostics;
using RemoteOne.Core;
using RemoteOne.Core.Vnc;

namespace RemoteOne.Tests;

/// <summary>连接真实的 TigerVNC，设置了 REMOTEONE_VNC_PASSWORD 才运行。桌面是纯红色，见 .github/workflows/ci.yml。</summary>
public sealed class VncServerTests : IDisposable
{
    sealed class ServerFactAttribute : FactAttribute
    {
        public ServerFactAttribute()
        {
            if (Password is null) Skip = "没有设置 REMOTEONE_VNC_PASSWORD";
        }
    }

    /// <summary>5909 只提供证书加密；5910 是 TigerVNC 的默认设置（匿名 TLS 或不加密）。</summary>
    const int EncryptedPort = 5909, DefaultPort = 5910;
    static readonly string? Password = Environment.GetEnvironmentVariable("REMOTEONE_VNC_PASSWORD");
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;
    int _prompts;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    VncSession Create(int port, bool requireEncryption = false, PictureQuality quality = PictureQuality.Auto) => new("127.0.0.1", port, new("", Password!),
        identity: new(new(Path.Combine(_directory, "certs.json")), _ => { _prompts++; return Task.FromResult(true); }),
        requireEncryption: requireEncryption, resizeRemote: true, quality: quality);

    static async Task Until(VncSession session, Task run, Func<RemoteFramebuffer, bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (session.Framebuffer.Gate)
                if (condition(session.Framebuffer)) return;
            if (run.IsCompleted) await run;
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "等待超时：" + what);
            await Task.Delay(50);
        }
    }

    static bool IsRed(RemoteFramebuffer f) =>
        f.Width > 0 && f.Pixels.AsSpan((f.Height - 5) * f.Stride + (f.Width - 5) * 4, 3).SequenceEqual((ReadOnlySpan<byte>)[0, 0, 255]);

    async Task ShowAndResize(VncSession session)
    {
        using var stop = new CancellationTokenSource();
        var run = session.RunAsync(stop.Token);
        await Until(session, run, IsRed, "红色桌面");
        session.RequestResize(2560, 1600, 2);
        await Until(session, run, f => (f.Width, f.Height) == (1280, 800) && IsRed(f), "改成 1280×800");
        session.RequestResize(1024, 768, 1);
        await Until(session, run, f => (f.Width, f.Height) == (1024, 768), "改回原尺寸");
        await stop.CancelAsync();
        await run;
    }

    [ServerFact]
    public async Task Encrypted_desktop_can_be_resized()
    {
        await ShowAndResize(Create(EncryptedPort, requireEncryption: true));
        Assert.Equal(1, _prompts);
    }

    [ServerFact]
    public async Task Every_quality_shows_the_desktop_and_the_latency()
    {
        foreach (var quality in Enum.GetValues<PictureQuality>())
        {
            var session = Create(DefaultPort, quality: quality);
            using var stop = new CancellationTokenSource();
            var run = session.RunAsync(stop.Token);
            await Until(session, run, IsRed, $"红色桌面（{quality}）");
            await Until(session, run, _ => session.Metrics.Latency is not null, "测到延迟");
            await stop.CancelAsync();
            await run;
        }
    }

    [ServerFact]
    public async Task Default_server_works_without_a_certificate()
    {
        await ShowAndResize(Create(DefaultPort));
        Assert.Equal(0, _prompts);
        await Assert.ThrowsAsync<RemoteSessionException>(() => Create(DefaultPort, requireEncryption: true).RunAsync(default));
    }
}
