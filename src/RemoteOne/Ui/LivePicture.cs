using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne.Ui;

/// <summary>正在运行的会话的小画面，隔一会儿更新。画面会话缩小显示，命令行显示最后几行，文件显示在哪个文件夹。换会话时由父组件用 key 重建。</summary>
public sealed partial class LivePicture(LiveSession session, int maxWidth, int maxHeight, int lines) : Component
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(1); // 刚连上的头一秒更勤，画面一到就换上

    readonly Ref<Element> _surface = new();
    readonly State<string> _text = new("");
    Bitmap? _picture;
    CancellationTokenSource? _stop;

    protected override Node Build()
    {
        if (session.Session is DesktopSession) return new DrawingSurface(Paint) { Ref = _surface, Class = "live-picture" };
        if (session.Terminal is { } terminal)
        {
            var palette = terminal.Screen.Palette;
            return new Div { Class = "live-picture text", Style = $"background-color:{Css(palette.Background)};color:{Css(palette.Foreground)}", Children = [new Text(_text.Value) { Class = "live-text" }] };
        }
        return new Div { Class = "live-picture none", Style = Tints.Art(session.Device.Tint), Children = [new Icon { Document = Icons.Of(session.Way), Size = maxWidth > 200 ? "30px" : "18px" }] };
    }

    static string Css(AwA.Arc.Terminal.TerminalRgb color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    protected override void OnMount() => Watch((_stop = new()).Token);

    protected override void OnUnmount()
    {
        _stop?.Cancel();
        _picture?.Dispose();
        _picture = null;
    }

    async void Watch(CancellationToken ct)
    {
        for (int i = 0; !ct.IsCancellationRequested; i++)
        {
            if (session.Terminal is { } terminal) _text.Value = LastLines(terminal);
            else if (session.Session is DesktopSession desktop && Picture.Shrink(desktop.Framebuffer, maxWidth, maxHeight, _picture) is { } next)
            {
                if (next != _picture) _picture?.Dispose();
                _picture = next;
                (_surface.Current as DrawingSurfaceElement)?.InvalidatePaint();
            }
            await Task.Delay(i < 5 ? Interval / 5 : Interval, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    string LastLines(Terminal terminal)
    {
        const int Columns = 60;
        var frame = terminal.Screen.CaptureFrame();
        List<string> rows = [.. frame.Rows.Select(row => string.Concat(Enumerable.Range(0, Math.Min(frame.Columns, Columns)).Select(x => row.TextAt(x) is { Length: > 0 } cell ? cell : " ")).TrimEnd())];
        int end = rows.FindLastIndex(l => l.Length > 0) + 1;
        return string.Join('\n', rows[Math.Max(0, end - lines)..end]);
    }

    void Paint(DrawingSurfacePaintContext context)
    {
        context.DrawingContext.FillRect(context.ContentBox, Color.Black);
        if (_picture is not null && context.ContentBox.Width > 0) context.DrawingContext.DrawImage(_picture, Picture.Cover(context.ContentBox, _picture), ImageSampling.Linear);
    }
}

/// <summary>一张不动的画面，铺满。</summary>
public sealed partial class StillPicture : Component
{
    public Bitmap Source { get; set; } = null!;

    protected override Node Build() => new DrawingSurface(context =>
    {
        if (context.ContentBox.Width > 0) context.DrawingContext.DrawImage(Source, Picture.Cover(context.ContentBox, Source), ImageSampling.Linear);
    }) { Class = "live-picture" };
}
