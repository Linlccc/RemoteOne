using System.Collections.Concurrent;
using System.Text;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne.Tests;

/// <summary>用假会话检查终端发出的按键，三个系统上都运行。</summary>
[Collection("界面")] // 一个进程里同时只能有一个 Application
public sealed class TerminalScreenTests : IDisposable
{
    sealed class FakeSession : TerminalSession
    {
        public ConcurrentQueue<byte[]> Written { get; } = new();
        public (int Columns, int Rows) Size { get; private set; }
        public override void Write(byte[] input) => Written.Enqueue(input);
        public List<(int Columns, int Rows)> Sizes { get; } = [];
        public override void Resize(int columns, int rows) => Sizes.Add(Size = (columns, rows));
        protected override Task RunCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Show(string text) => _ = ReceiveAsync(Encoding.UTF8.GetBytes(text), default);
        public string Sent()
        {
            string sent = Encoding.UTF8.GetString([.. Written.SelectMany(b => b)]);
            Written.Clear();
            return sent;
        }
    }

    sealed class TestApp(Node view) : Application
    {
        protected override Node CreateMainView() => view;
    }

    readonly State<int> _fontSize = new(14);
    readonly HeadlessPlatform _platform = new() { DefaultScale = 1 };
    readonly SoftwareRenderBackend _renderer = new();
    readonly ManualUIClock _clock = new();
    readonly HeadlessWindow _window;
    readonly IDisposable _app;
    readonly FakeSession _session = new();
    readonly Terminal _terminal;

    public TerminalScreenTests()
    {
        _terminal = new Terminal(_session, _platform.Dispatcher);
        _window = (HeadlessWindow)_platform.CreateWindow(new WindowOptions { Size = new Size(800, 500) });
        var lifetime = new SingleViewApplicationLifetime(_window, _platform, _renderer, new DefaultTextEngine(new FontCollection { SystemFonts = SystemFonts.Default }))
        {
            HostConfiguring = host => { host.Root.Clock = _clock; host.UseFluentTheme(); },
        };
        _app = lifetime.Attach(new TestApp(new TerminalScreen(_terminal, _fontSize)));
        Frames();
        _session.Sent();
    }

    public void Dispose()
    {
        _app.Dispose();
        _terminal.Dispose();
        _renderer.Dispose();
    }

    void Frames(int count = 6)
    {
        for (int i = 0; i < count; i++) { _clock.Advance(_platform.FrameInterval); _platform.RunFrame(); }
    }

    [Fact]
    public void Fills_the_window_and_reports_its_size()
    {
        Assert.InRange(_session.Size.Columns, 80, 110);
        Assert.InRange(_session.Size.Rows, 20, 35);
        int rows = _session.Size.Rows;
        _window.Resize(new Size(800, 300), 1);
        Frames();
        Assert.InRange(_session.Size.Rows, 8, rows - 5);
    }

    /// <summary>行数变少时下面还有空行，不能把上面的内容推走。</summary>
    [Fact]
    public void Shrinking_keeps_the_text_in_place()
    {
        _session.Show("one\r\ntwo\r\nthree\r\nfour\r\nfive\r\n");
        Frames(20);
        Assert.StartsWith("one", _terminal.Screen.CaptureFrame().Rows[0].GetPlainText());
        _session.Sizes.Clear();
        _fontSize.Value = 17;
        Frames(20);
        Assert.True(_session.Sizes.TrueForAll(s => s.Rows > 10), string.Join(' ', _session.Sizes));
        Assert.StartsWith("one", _terminal.Screen.CaptureFrame().Rows[0].GetPlainText());
        Assert.InRange(_session.Size.Columns, 60, 90);
        _window.Resize(new Size(800, 200), 1);
        Frames();
        var frame = _terminal.Screen.CaptureFrame();
        Assert.StartsWith("one", frame.Rows[0].GetPlainText());
        Assert.Equal(5, frame.Cursor.Row); // 光标还在最后一行文字的下面
    }

    [Fact]
    public void Keys_and_text_are_sent_without_losing_spaces()
    {
        _window.TypeText("ls  -l 中 文");
        _window.TypeKey(PhysicalKey.Space, KeyModifiers.None);
        _window.TypeKey(PhysicalKey.Enter, KeyModifiers.None);
        _window.TypeKey(PhysicalKey.ArrowUp, KeyModifiers.None);
        _window.TypeKey(PhysicalKey.KeyC, KeyModifiers.Control);
        Frames();
        Assert.Equal("ls  -l 中 文 \r\e[A\u0003", _session.Sent());
    }

    [Fact]
    public async Task Pasted_text_cannot_leave_paste_mode_and_the_remote_cannot_change_the_clipboard()
    {
        _session.Show("\e[?2004h\e]52;c;aGFja2Vk\a"); // 打开括号粘贴，再试着写入剪贴板“hacked”
        Frames();
        Assert.NotEqual("hacked", await _window.Clipboard!.GetTextAsync());
        await _window.Clipboard.SetTextAsync("a\nb\e[201~rm");
        _window.TypeKey(PhysicalKey.KeyV, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control | KeyModifiers.Shift);
        Frames();
        string sent = _session.Sent();
        Assert.StartsWith("\e[200~a", sent);
        Assert.EndsWith("\e[201~", sent);
        Assert.Equal(1, sent.Split("\e[201~").Length - 1);
    }
}
