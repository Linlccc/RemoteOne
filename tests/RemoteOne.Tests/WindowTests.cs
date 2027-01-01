using System.Diagnostics;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;

namespace RemoteOne.Tests;

/// <summary>标签拖成独立窗口。用真正的多窗口程序运行，只是没有显示出来。</summary>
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
        await Click(0, "new-profile");
        await Until(() => ShellTests.Slot(Windows[0].Host!.Root.RootElement, "arc-segmented-item", "VNC") is not null, "表单");
        await ClickAt(0, Center(ShellTests.Slot(Windows[0].Host!.Root.RootElement, "arc-segmented-item", "VNC")!));
        foreach (var (id, text) in new[] { ("host", "127.0.0.1"), ("port", server.Port.ToString()), ("name", name) })
        {
            await Click(0, id);
            for (int i = 0; i < 6; i++) Native(0).TypeKey(PhysicalKey.Backspace);
            Native(0).TypeText(text);
        }
        await Click(0, "connect");
        await Until(() => server.UpdateRequests.Count > 0, "连上");
    }

    [Fact]
    public void Tabs_move_between_windows_without_reconnecting()
    {
        using FakeVncServer first = new(), second = new();
        Run(async () =>
        {
            await OpenVnc(first, "甲");
            await Click(0, "home");
            await OpenVnc(second, "乙");

            // 拖出窗口
            await Drag(0, "tab-1", new Point(1300, 300));
            await Until(() => Windows.Count == 2 && Find(1, "tab-0") is not null, "新窗口");
            Assert.Equal("乙", Windows[1].Title);
            Assert.Null(Find(0, "tab-1"));
            Assert.Null(Find(1, "home"));
            Assert.Equal(new Point(1300 + 100 - 120, 300 + 100 - 24), Windows[1].Position);
            while (second.Keys.TryTake(out _)) { }
            Native(1).TypeKey(PhysicalKey.KeyB);
            Assert.True(second.Keys.TryTake(out var key, 2000)); // 还是原来的连接
            Assert.Equal(0x62u, key.Item1);

            // 只有一个标签的窗口：拖的是整个窗口
            await Drag(1, "tab-0", new Point(-300, 700));
            Assert.Equal(2, Windows.Count);
            Assert.Equal(new Point(1280 - 300 - 120, 376 + 700 - 24), Windows[1].Position);
            Windows[1].Position = new Point(1300, 100);

            // 主窗口的标签拖进独立窗口，和那边的并排
            await Drag(0, "tab-0", new Point(1200 + 40, 250));
            await Until(() => Find(1, "tab-1") is not null, "放进另一个窗口");
            Assert.Equal(2, Find(1, "panes")!.Children.Count(c => c.Id?.StartsWith("pane-tab-item-") == true));
            Assert.NotNull(Find(0, "nav-connections")); // 主窗口回到主页
            Screenshot(1, "window-split");

            // 在主页点已经打开的连接，会切到它所在的窗口
            await Click(0, "profile-connect-1");
            Assert.Null(Find(0, "tab-0"));
            Assert.True(Windows[1].IsActive);
            Assert.Contains("selected", Find(1, "tab-0")!.Parent!.ClassName + Find(1, "tab-1")!.Parent!.ClassName);

            // 关主窗口会结束程序，先问
            Native(0).Close();
            await Until(() => Find(0, "confirm-ok") is not null, "先确认");
            Screenshot(0, "window-close");
            await Click(0, "confirm-cancel");
            Assert.Equal(2, Windows.Count);

            await Click(1, "return-main");
            await Until(() => Windows.Count == 1 && Find(0, "tab-1") is not null, "放回主窗口");
            await Click(0, "tab-1");
            foreach (var server in new[] { first, second }) while (server.Keys.TryTake(out _)) { }
            Native(0).TypeKey(PhysicalKey.KeyC);
            Assert.True(FakeVncServerKeys(first, second));
        });
        Assert.Empty(_errors);

        static bool FakeVncServerKeys(FakeVncServer a, FakeVncServer b) => a.Keys.TryTake(out _, 1000) || b.Keys.TryTake(out _, 1000);
    }

    [Fact]
    public void Closing_the_last_tab_closes_its_window()
    {
        using var server = new FakeVncServer();
        Run(async () =>
        {
            await OpenVnc(server, "甲");
            await Drag(0, "tab-0", new Point(-200, 300));
            await Until(() => Windows.Count == 2 && Find(1, "disconnect") is not null, "新窗口");
            await Click(1, "disconnect");
            await Until(() => Windows.Count == 1, "窗口关闭");
            Assert.NotNull(Find(0, "nav-connections"));
        });
        Assert.Empty(_errors);
    }
}
