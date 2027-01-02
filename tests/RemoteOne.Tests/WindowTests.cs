using System.Diagnostics;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;
using PreferencesStore = RemoteOne.Core.PreferencesStore;

namespace RemoteOne.Tests;

/// <summary>会话拖成独立窗口。用真正的多窗口程序运行，只是没有显示出来。</summary>
[Collection("界面")]
public sealed class WindowTests : IDisposable
{
    readonly string _directory = Directory.CreateTempSubdirectory("remoteone").FullName;
    readonly HeadlessPlatform _platform = new() { DefaultScale = 1 };
    readonly List<string> _errors = [];

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    sealed class TestApp(string directory) : Application
    {
        protected override Node CreateMainView() => new Shell(new Workspace(directory, Path.Combine(directory, "ssh")))
        {
            IsMain = true,
            OpenWindow = (page, at) => new Window(new WindowOptions { Size = new Size(800, 500), Position = at, StartupLocation = WindowStartupLocation.Manual }) { Content = page }.Show(),
        };

        protected override void ConfigureMainWindow(WindowOptions options) =>
            (options.Size, options.Position, options.StartupLocation) = (new Size(1000, 700), new Point(100, 100), WindowStartupLocation.Manual);
    }

    void Run(Func<Task> body)
    {
        Exception? failure = null;
        var app = new TestApp(_directory);
        _platform.Dispatcher.Post(async () =>
        {
            try { await body(); }
            catch (Exception e) { failure = e; }
            finally { app.Lifetime!.Shutdown(); }
        });
        AwAppBuilder.Create().UsePlatform(_platform).UseSoftwareRenderer().UseSynchronizationContext().UseShutdownMode(ShutdownMode.OnMainWindowClose)
            .ConfigureHost((host, _) => { host.Root.Diagnostic += d => { if (d.Severity == DiagnosticSeverity.Error) _errors.Add(d.ToString()!); }; TestTheme.Use(host); })
            .RunApplication(app);
        if (failure is not null) throw new Exception(failure.Message, failure);
    }

    static IReadOnlyList<Window> Windows => ((DesktopApplicationLifetime)Application.Current!.Lifetime!).Windows;

    static Element? Find(int window, string id) => window < Windows.Count && Windows[window].Host is { } host ? Search(host.Root.RootElement, id) : null;

    static Element? Search(Element e, string id) => e.Id == id ? e : e.Children.Select(c => Search(c, id)).FirstOrDefault(f => f is not null);

    static async Task Until(Func<bool> condition, string what)
    {
        for (var watch = Stopwatch.StartNew(); !condition(); await Task.Delay(10))
            if (watch.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("等待超时：" + what);
        await Task.Delay(120); // 排版跟上
    }

    static Point Center(Element e) => e.GetBoundingClientRect() is var r ? new(r.X + r.Width / 2, r.Y + r.Height / 2) : default;

    async Task Click(int window, string id)
    {
        await Until(() => Find(window, id) is not null, id);
        await ClickAt(window, Center(Find(window, id)!));
    }

    async Task ClickAt(int window, Point at)
    {
        Send(window, RawPointerEventType.Move, at, PointerButtons.None, PointerButtons.None);
        Send(window, RawPointerEventType.Down, at, PointerButtons.Left, PointerButtons.Left);
        Send(window, RawPointerEventType.Up, at, PointerButtons.Left, PointerButtons.None);
        await Task.Delay(120);
    }

    async Task Drag(int window, string id, Point to)
    {
        var from = Center(Find(window, id)!);
        Send(window, RawPointerEventType.Move, from, PointerButtons.None, PointerButtons.None);
        Send(window, RawPointerEventType.Down, from, PointerButtons.Left, PointerButtons.Left);
        for (int i = 1; i <= 10; i++)
        {
            Send(window, RawPointerEventType.Move, new(from.X + (to.X - from.X) * i / 10, from.Y + (to.Y - from.Y) * i / 10), PointerButtons.None, PointerButtons.Left);
            await Task.Delay(20);
        }
        Screenshot(window, $"window-drag-{id}");
        Send(window, RawPointerEventType.Up, to, PointerButtons.Left, PointerButtons.None);
        await Task.Delay(200);
    }

    HeadlessWindow Native(int window) => (HeadlessWindow)Windows[window].Host!.Window;

    void Send(int window, RawPointerEventType type, Point at, PointerButtons changed, PointerButtons held) =>
        Native(window).SendPointer(new RawPointerEvent(type, PointerType.Mouse, 1, at, changed, held, KeyModifiers.None, _platform.Clock.Now));

    void Screenshot(int window, string name)
    {
        if (Environment.GetEnvironmentVariable("REMOTEONE_SCREENSHOTS") is { Length: > 0 } dir && Native(window).Framebuffer is { } picture)
            PngCodec.Save(picture, Path.Combine(dir, name + ".png"));
    }

    async Task OpenVnc(FakeVncServer server, string name)
    {
        await Until(() => Find(0, "wall") is not null, "主页");
        await Click(0, "device-" + name);
        await Until(() => server.UpdateRequests.Count > 0, "连上");
    }

    void Prepare(params (string Name, FakeVncServer Server)[] servers)
    {
        new LibraryStore(Path.Combine(_directory, "library.json")).Save(new() { Devices = [.. servers.Select(s => new Device { Name = s.Name, Address = "127.0.0.1", Vnc = new() { Port = s.Server.Port } })] });
        new PreferencesStore(Path.Combine(_directory, "preferences.json")).Save(new() { ChecksPresence = false });
    }

    [Fact]
    public void Sessions_move_between_windows_without_reconnecting()
    {
        using FakeVncServer first = new(), second = new();
        Prepare(("甲", first), ("乙", second));
        Run(async () =>
        {
            await OpenVnc(first, "甲");
            await Click(0, "home");
            await OpenVnc(second, "乙");

            // 拖出窗口
            await Drag(0, "thumb-1", new Point(1300, 300));
            await Until(() => Windows.Count == 2 && Find(1, "thumb-0") is not null, "新窗口");
            Assert.Equal("乙", Windows[1].Title);
            Assert.Null(Find(0, "thumb-1"));
            Assert.Null(Find(1, "home"));
            Assert.Equal(new Point(1300 + 100 - 44, 300 + 100 - 80), Windows[1].Position);
            while (second.Keys.TryTake(out _)) { }
            Native(1).TypeKey(PhysicalKey.KeyB);
            Assert.True(second.Keys.TryTake(out var key, 2000)); // 还是原来的连接
            Assert.Equal(0x62u, key.Keysym);

            // 只有一个会话的窗口：拖的是整个窗口
            await Drag(1, "thumb-0", new Point(-300, 700));
            Assert.Equal(2, Windows.Count);
            Assert.Equal(new Point(1356 - 300 - 44, 320 + 700 - 80), Windows[1].Position);
            Windows[1].Position = new Point(1300, 100);

            // 主窗口的拖进独立窗口，和那边的并排
            await Drag(0, "thumb-0", new Point(1200 + 88 + 40, 250));
            await Until(() => Find(1, "thumb-1") is not null, "放进另一个窗口");
            Assert.Equal(2, Find(1, "panes")!.Children.Count(c => c.Id?.StartsWith("pane-") == true));
            Assert.NotNull(Find(0, "wall")); // 主窗口回到主页
            Screenshot(1, "window-split");

            // 在主页点已经打开的设备，会切到它所在的窗口
            await Click(0, "device-乙");
            Assert.Null(Find(0, "thumb-0"));
            Assert.True(Windows[1].IsActive);
            Assert.Equal("乙", Windows[1].Title);

            // 关主窗口会结束程序，先问
            Native(0).Close();
            await Until(() => Find(0, "closing-ok") is not null, "先确认");
            Screenshot(0, "window-close");
            await Click(0, "closing-cancel");
            Assert.Equal(2, Windows.Count);

            await Click(1, "return-main");
            await Until(() => Windows.Count == 1 && Find(0, "thumb-1") is not null, "放回主窗口");
            await Click(0, "thumb-1");
            foreach (var server in new[] { first, second }) while (server.Keys.TryTake(out _)) { }
            Native(0).TypeKey(PhysicalKey.KeyC);
            Assert.True(first.Keys.TryTake(out _, 1000) || second.Keys.TryTake(out _, 1000));
        });
        Assert.Empty(_errors);
    }

    [Fact]
    public void Closing_the_last_session_closes_its_window()
    {
        using var server = new FakeVncServer();
        Prepare(("甲", server));
        Run(async () =>
        {
            await OpenVnc(server, "甲");
            await Drag(0, "thumb-0", new Point(-200, 300));
            await Until(() => Windows.Count == 2 && Find(1, "close-0") is not null, "新窗口");
            Send(1, RawPointerEventType.Move, Center(Find(1, "thumb-0")!), PointerButtons.None, PointerButtons.None); // 指到才出现关闭按钮
            await Task.Delay(120);
            await Click(1, "close-0");
            await Until(() => Windows.Count == 1, "窗口关闭");
            Assert.NotNull(Find(0, "wall"));
        });
        Assert.Empty(_errors);
    }
}
