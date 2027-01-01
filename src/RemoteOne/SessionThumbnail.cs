using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>主页上的小画面，每秒更新。画面会话缩小显示，命令行显示最后几行。换会话时由父组件用 key 重建。</summary>
internal sealed partial class SessionThumbnail(SessionTab tab) : Component
{
    // 显示成 176×110，按两倍取样
    const int MaxWidth = 352, MaxHeight = 220, Lines = 11, Columns = 46;
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    readonly Ref<Element> _surface = new();
    readonly State<string> _text = new("");
    Bitmap? _picture;
    CancellationTokenSource? _stop;

    protected override Node Build()
    {
        if (tab.Terminal is null) return new DrawingSurface(Paint) { Ref = _surface, Class = "thumbnail" };
        var palette = tab.Terminal.Screen.Palette;
        return new Div
        {
            Class = "thumbnail text",
            Style = $"background-color:{Css(palette.Background)};color:{Css(palette.Foreground)}",
            Children = [new Text(_text.Value) { Class = "thumbnail-text" }],
        };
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
        while (!ct.IsCancellationRequested)
        {
            if (tab.Terminal is { } terminal) _text.Value = LastLines(terminal);
            else if (tab.Session is DesktopSession session && TakePicture(session.Framebuffer)) (_surface.Current as DrawingSurfaceElement)?.InvalidatePaint();
            await Task.Delay(Interval, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    static string LastLines(Terminal terminal)
    {
        var frame = terminal.Screen.CaptureFrame();
        List<string> lines = [.. frame.Rows.Select(row => string.Concat(Enumerable.Range(0, Math.Min(frame.Columns, Columns)).Select(x => row.TextAt(x) is { Length: > 0 } cell ? cell : " ")).TrimEnd())];
        int end = lines.FindLastIndex(l => l.Length > 0) + 1;
        return string.Join('\n', lines[Math.Max(0, end - Lines)..end]);
    }

    /// <summary>缩小到正好够显示；每个点取四处的平均，细线不会时有时无。</summary>
    bool TakePicture(RemoteFramebuffer source)
    {
        lock (source.Gate)
        {
            if (source.Width == 0) return false;
            double scale = Math.Max(1, Math.Max((double)source.Width / MaxWidth, (double)source.Height / MaxHeight));
            int width = Math.Max(1, (int)(source.Width / scale)), height = Math.Max(1, (int)(source.Height / scale));
            var format = source.Order == PixelOrder.Bgra ? PixelFormat.Bgra8888 : PixelFormat.Rgba8888;
            if (_picture is null || _picture.Width != width || _picture.Height != height)
            {
                _picture?.Dispose();
                _picture = new(new PixelSize(width, height), format);
            }
            int half = (int)(scale / 2);
            for (int y = 0; y < height; y++)
            {
                var row = _picture.GetRow(y);
                int top = (int)(y * scale) * source.Width, bottom = Math.Min((int)(y * scale) + half, source.Height - 1) * source.Width;
                for (int x = 0; x < width; x++)
                {
                    int left = (int)(x * scale), right = Math.Min(left + half, source.Width - 1);
                    for (int c = 0; c < 3; c++)
                        row[x * 4 + c] = (byte)((source.Pixels[(top + left) * 4 + c] + source.Pixels[(top + right) * 4 + c] + source.Pixels[(bottom + left) * 4 + c] + source.Pixels[(bottom + right) * 4 + c]) / 4);
                    row[x * 4 + 3] = 255;
                }
            }
            _picture.Invalidate();
            return true;
        }
    }

    void Paint(DrawingSurfacePaintContext context)
    {
        var box = context.ContentBox;
        context.DrawingContext.FillRect(box, Color.Black);
        if (_picture is null || box.Width <= 0) return;
        float scale = Math.Min(box.Width / _picture.Width, box.Height / _picture.Height), w = _picture.Width * scale, h = _picture.Height * scale;
        context.DrawingContext.DrawImage(_picture, new Rect(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h), ImageSampling.Linear);
    }
}
