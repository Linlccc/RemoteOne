using System.Diagnostics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using RemoteOne.Core;
using PreferencesStore = RemoteOne.Core.PreferencesStore;

namespace RemoteOne.Tests;

/// <summary>在无窗口后端上运行真实界面。每个测试有自己的数据文件夹和窗口。</summary>
[Collection("界面")] // 一个进程里同时只能有一个 Application
public abstract class UiTest : IDisposable
{
    protected string Folder { get; } = Directory.CreateTempSubdirectory("remoteone").FullName;
    protected HeadlessPlatform Platform { get; } = new() { DefaultScale = 1 };
    protected HeadlessWindow Window { get; }
    protected List<string> Errors { get; } = [];
    protected Shell Shell { get; private set; } = null!;
    protected Workspace Workspace => Shell.Workspace;
    protected UIHost Host => _lifetime.Host!;

    readonly SoftwareRenderBackend _renderer = new();
    readonly ManualUIClock _clock = new();
    readonly SingleViewApplicationLifetime _lifetime;
    IDisposable? _session;

    sealed class TestApp(Shell shell) : Application
    {
        protected override Node CreateMainView() => shell;
    }

    protected UiTest(int width = 1240, int height = 800)
    {
        Platform.ReducedMotionPreference.PrefersReducedMotion = true; // 截图和点击不用等动画
        Window = (HeadlessWindow)Platform.CreateWindow(new WindowOptions { Size = new Size(width, height) });
        _lifetime = new(Window, Platform, _renderer, new DefaultTextEngine(new FontCollection { SystemFonts = SystemFonts.Default }))
        {
            HostConfiguring = host =>
            {
                host.Root.Clock = _clock;
                host.Root.Diagnostic += d => { if (d.Severity == DiagnosticSeverity.Error) Errors.Add(d.ToString()!); };
                TestTheme.Use(host);
            },
        };
    }

    /// <summary>写好数据后打开界面。</summary>
    protected void Start(Library? library = null, Preferences? preferences = null)
    {
        new LibraryStore(Path.Combine(Folder, "library.json")).Save(library ?? new());
        new PreferencesStore(Path.Combine(Folder, "preferences.json")).Save(preferences ?? new() { ChecksPresence = false });
        Open();
    }

    /// <summary>直接打开界面，用文件夹里已有的数据。</summary>
    protected void Open()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "ssh"));
        Shell = new(new Workspace(Folder, Path.Combine(Folder, "ssh"))) { IsMain = true };
        _session = _lifetime.Attach(new TestApp(Shell));
        Frames();
    }

    public virtual void Dispose()
    {
        _session?.Dispose();
        _renderer.Dispose();
        Directory.Delete(Folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>重新读出存下的列表。</summary>
    protected Library Saved => new LibraryStore(Path.Combine(Folder, "library.json")).Load()!;

    protected void Frames(int count = 6)
    {
        for (int i = 0; i < count; i++)
        {
            _clock.Advance(Platform.FrameInterval);
            Platform.RunFrame();
        }
    }

    protected void Until(Func<bool> condition, string what, int seconds = 10)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(seconds))
            {
                Shot("timeout-" + GetType().Name);
                Assert.Fail($"等待超时：{what}\n{string.Join('\n', Errors)}");
            }
            Frames(1);
            Thread.Sleep(5);
        }
        Frames();
    }

    protected void Appears(string id) => Until(() => Find(id) is not null, $"出现 #{id}");
    protected void Vanishes(string id) => Until(() => Find(id) is null, $"#{id} 消失");

    protected Element? Find(string id) => Search(Host.Root.RootElement, e => e.Id == id);
    protected Element The(string id) => Find(id) ?? throw new InvalidOperationException($"找不到 #{id}");
    protected static string TextOf(Element e) => string.Concat(e.TextContent);
    protected string TextOf(string id) => TextOf(The(id));

    protected static Element? Search(Element e, Func<Element, bool> isIt)
    {
        if (isIt(e)) return e;
        foreach (var child in e.Children)
            if (Search(child, isIt) is { } found) return found;
        return null;
    }

    protected Element? Slot(string slot, string text) =>
        Search(Host.Root.RootElement, e => e.Attributes.Any(a => a.Key == "data-slot" && a.Value == slot) && TextOf(e).StartsWith(text, StringComparison.Ordinal));

    protected static Point Center(Element e)
    {
        var r = e.GetBoundingClientRect();
        return new(r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    /// <summary>点一个元素；在滚动区域外时先滚过去。</summary>
    protected void Click(string id, PointerButtons button = PointerButtons.Left, KeyModifiers modifiers = KeyModifiers.None) => Click(The(id), button, modifiers);

    protected void Click(Element element, PointerButtons button = PointerButtons.Left, KeyModifiers modifiers = KeyModifiers.None)
    {
        for (var parent = element.Parent as Element; parent is not null; parent = parent.Parent as Element)
            if (parent.ScrollController is { } scroll && scroll.MaxOffset.Y > 0) { _ = scroll.ScrollIntoView(element); Frames(30); }
        ClickAt(Center(element), button, modifiers);
    }

    protected void ClickAt(Point p, PointerButtons button = PointerButtons.Left, KeyModifiers modifiers = KeyModifiers.None)
    {
        Pointer(RawPointerEventType.Move, p, PointerButtons.None, PointerButtons.None, modifiers);
        Pointer(RawPointerEventType.Down, p, button, button, modifiers);
        Pointer(RawPointerEventType.Up, p, button, PointerButtons.None, modifiers);
        Frames();
    }

    protected void Hover(Point p)
    {
        Pointer(RawPointerEventType.Move, p, PointerButtons.None, PointerButtons.None);
        Frames();
    }

    /// <summary>按住左键从一处拖到另一处；<paramref name="before"/> 在松开之前调用。</summary>
    protected void Drag(Point from, Point to, Action? before = null)
    {
        Pointer(RawPointerEventType.Move, from, PointerButtons.None, PointerButtons.None);
        Pointer(RawPointerEventType.Down, from, PointerButtons.Left, PointerButtons.Left);
        for (int i = 1; i <= 8; i++)
        {
            Pointer(RawPointerEventType.Move, new(from.X + (to.X - from.X) * i / 8, from.Y + (to.Y - from.Y) * i / 8), PointerButtons.None, PointerButtons.Left);
            Frames(2);
        }
        before?.Invoke();
        Pointer(RawPointerEventType.Up, to, PointerButtons.Left, PointerButtons.None);
        Frames();
    }

    protected void Pointer(RawPointerEventType type, Point p, PointerButtons changed, PointerButtons held, KeyModifiers modifiers = KeyModifiers.None)
    {
        // 和真实程序一样，await 之后回到界面线程。只在这时安装，否则测试框架自己的等待也会排进这个没人处理的队列
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(Platform.Dispatcher);
        Window.SendPointer(new RawPointerEvent(type, PointerType.Mouse, 1, p, changed, held, modifiers, _clock.Now));
    }

    /// <summary>直接调用界面的方法，await 之后也回到界面线程。</summary>
    protected void Do(Action run)
    {
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(Platform.Dispatcher);
        run();
        Frames();
    }

    protected void Key(PhysicalKey key, KeyModifiers modifiers = KeyModifiers.None)
    {
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(Platform.Dispatcher);
        Window.TypeKey(key, modifiers);
        Frames();
    }

    /// <summary>程序自己的快捷键（见 <see cref="Shortcuts"/>）。</summary>
    protected void Shortcut(PhysicalKey key) => Key(key, OperatingSystem.IsMacOS() ? KeyModifiers.Control | KeyModifiers.Alt : KeyModifiers.Control | KeyModifiers.Alt);

    protected void Type(string text)
    {
        using var context = AwAUI.Threading.DispatcherSynchronizationContext.Install(Platform.Dispatcher);
        Window.TypeText(text);
        Frames();
    }

    /// <summary>把输入框里的内容换成 <paramref name="text"/>。</summary>
    protected void Fill(string id, string text)
    {
        Click(id);
        Key(PhysicalKey.KeyA, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);
        Key(PhysicalKey.Backspace);
        if (text.Length > 0) Type(text);
    }

    /// <summary>文字正好是 <paramref name="text"/> 的最里面那个元素。</summary>
    protected Element? Labeled(string text, Element? within = null)
    {
        var found = Search(within ?? Host.Root.RootElement, e => TextOf(e) == text);
        while (found?.Children.FirstOrDefault(c => TextOf(c) == text) is { } inner) found = inner;
        return found;
    }

    /// <summary>在 <paramref name="id"/> 里选以 <paramref name="text"/> 开头的一项，分段按钮或下拉框都可以。</summary>
    protected void Choose(string id, string text)
    {
        if (Labeled(text, The(id)) is { } segment)
        {
            Click(segment);
            return;
        }
        Click(id);
        Frames(20);
        var option = Search(Host.Root.RootElement, e => e.Role == Role.Option && TextOf(e).StartsWith(text, StringComparison.Ordinal));
        Click(option ?? throw new InvalidOperationException($"#{id} 里找不到“{text}”"));
        Frames(20);
    }

    /// <summary>右键点 <paramref name="id"/>，选菜单里以 <paramref name="text"/> 开头的一项。</summary>
    protected void Menu(string id, string text, bool isRightClick = true)
    {
        Click(id, isRightClick ? PointerButtons.Right : PointerButtons.Left);
        Frames(20);
        Click(Slot("arc-menu-item", text) ?? throw new InvalidOperationException($"菜单里找不到“{text}”"));
        Frames(20);
    }

    /// <summary>设置 REMOTEONE_SCREENSHOTS 时保存截图，方便人工查看。</summary>
    protected void Shot(string name)
    {
        if (Environment.GetEnvironmentVariable("REMOTEONE_SCREENSHOTS") is { Length: > 0 } directory)
            PngCodec.Save(Window.Framebuffer!, Path.Combine(directory, name + ".png"));
    }

    protected Color PixelAt(float x, float y) => Window.Framebuffer!.GetPixel((int)x, (int)y);

    /// <summary>命令行画面上的文字。</summary>
    protected static string ScreenOf(LiveSession session) => session.Terminal is { } terminal ? string.Join('\n', terminal.Screen.CaptureFrame().Rows.Select(r => r.GetPlainText().TrimEnd())) : "";
}
