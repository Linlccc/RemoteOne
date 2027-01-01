using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>
/// 显示一个会话的画面并转发输入。一个实例只服务一个会话，换会话时由父组件用 key 重建。
/// </summary>
public sealed partial class RemoteScreen : Component
{
    // AwAUI 把一格滚轮换算成 3 行、共 100 逻辑像素；协议用 1/120 格
    const float WheelUnitsPerPixel = 1.2f;

    readonly Ref<Element> _surface = new();
    readonly PressedKeys _keys;
    Bitmap? _frame, _cursor;
    CursorImage? _cursorImage;
    Point? _pointer;
    PointerButtons _buttons;
    IDispatcher? _dispatcher;
    float _wheelX, _wheelY;
    int _presentQueued;
    bool _useSystemCursor;
    MacCursor? _systemCursor;

    readonly bool _viewOnly;
    readonly Action<RemoteScreen>? _mounted;
    readonly Func<bool>? _takesFocus;
    readonly State<bool>? _actualSize;
    Point _pan = new(0.5f, 0.5f); // 放不下时看哪一块，按比例

    /// <param name="viewOnly">只显示画面，不发送鼠标和键盘。</param>
    /// <param name="commandAsControl">在 Mac 上把 Command 当作 Ctrl 发送。</param>
    /// <param name="mounted">画面真正显示时调用，把实例交给父组件。</param>
    /// <param name="actualSize">按原始大小显示，放不下时随鼠标移动。</param>
    /// <param name="takesFocus">出现时要不要拿键盘焦点；分屏时只有一个可以。</param>
    public RemoteScreen(DesktopSession session, bool viewOnly = false, bool commandAsControl = false, Action<RemoteScreen>? mounted = null, Func<bool>? takesFocus = null, State<bool>? actualSize = null)
    {
        _actualSize = actualSize;
        _mounted = mounted;
        _takesFocus = takesFocus;
        Session = session;
        _viewOnly = viewOnly;
        // 在 PressedKeys 之后替换：它要靠 Command 键补发 macOS 不上报的抬起
        _keys = new PressedKeys(commandAsControl && OperatingSystem.IsMacOS() ? key => session.SendKey(CommandToControl(key)) : session.SendKey);
    }

    internal static KeyInput CommandToControl(KeyInput key) => key.Code switch
    {
        "MetaLeft" => key with { Code = "ControlLeft", Key = "Control" },
        "MetaRight" => key with { Code = "ControlRight", Key = "Control" },
        _ => key,
    };

    public DesktopSession Session { get; }

    protected override Node Build()
    {
        if (_actualSize?.Value is not null) Repaint(); // 切换缩放方式时要重画
        return CreateSurface();
    }

    DrawingSurface CreateSurface() => new(Paint)
    {
        Ref = _surface,
        TabIndex = 0,
        AriaLabel = "远程桌面画面",
        Style = "flex:1;min-width:0;align-self:stretch;outline:none;cursor:" + (_cursorImage is null ? "default" : "none"),
        OnContentBoxChanged = (box, scale) => Session.RequestResize((int)MathF.Round(box.Width * scale), (int)MathF.Round(box.Height * scale), scale),
        OnPointerDown = e =>
        {
            e.CurrentTarget?.SetPointerCapture(e.PointerId);
            ForwardPointer(e);
        },
        OnPointerUp = ForwardPointer,
        OnPointerMove = ForwardPointer,
        OnPointerCancel = e => ReleaseButtons(e.Position),
        OnPointerLeave = _ =>
        {
            _pointer = null;
            if (_cursor is not null) Repaint();
        },
        OnWheel = ForwardWheel,
        OnKeyDown = e => ForwardKey(e, down: true),
        OnKeyUp = e => ForwardKey(e, down: false),
        OnBlur = _ => _keys.ReleaseAll(),
    };

    /// <summary>让键盘输入回到远端。</summary>
    public void Focus() => _surface.Current?.Focus();

    protected override void OnMount()
    {
        _dispatcher = Root?.Host?.Dispatcher;
        _useSystemCursor = OperatingSystem.IsMacOS() && Root?.Host?.Window.TryGetPlatformHandle() is not null;
        Session.EventRaised += OnSessionEvent;
        _mounted?.Invoke(this);
        if (_takesFocus?.Invoke() != false) Focus();
        SetCursor(Session.Cursor);
        Present();
    }

    protected override void OnUnmount()
    {
        Session.EventRaised -= OnSessionEvent;
        // 切到别的标签时会话还在继续，按住的键和鼠标按钮要在远端松开
        _keys.ReleaseAll();
        if (_pointer is { } pointer) ReleaseButtons(pointer);
        _dispatcher = null;
        _frame?.Dispose();
        _cursor?.Dispose();
        (_frame, _cursor) = (null, null);
        if (OperatingSystem.IsMacOS()) _systemCursor?.Dispose();
        _systemCursor = null;
    }

    // ---------------------------------------------------------------- 画面

    void OnSessionEvent(SessionEvent e)
    {
        switch (e)
        {
            case FrameUpdated:
                // 界面来不及画时合并多次更新，脏区由 Framebuffer 累积
                if (Interlocked.Exchange(ref _presentQueued, 1) == 0) _dispatcher?.Post(Present);
                break;
            case CursorChanged cursor:
                _dispatcher?.Post(() => SetCursor(cursor.Image));
                break;
        }
    }

    void Present()
    {
        Volatile.Write(ref _presentQueued, 0);
        if (_dispatcher is null) return;
        var source = Session.Framebuffer;
        if (_frame is null || !source.CopyDirtyTo(_frame.Address, _frame.RowBytes, _frame.Width, _frame.Height, full: false))
        {
            Bitmap next;
            do
            {
                int width, height;
                lock (source.Gate) (width, height) = (source.Width, source.Height);
                if (width == 0) return;
                next = new Bitmap(new PixelSize(width, height), source.Order == PixelOrder.Bgra ? PixelFormat.Bgra8888 : PixelFormat.Rgba8888);
            } while (!source.CopyDirtyTo(next.Address, next.RowBytes, next.Width, next.Height, full: true));
            _frame?.Dispose();
            _frame = next;
        }
        _frame.Invalidate();
        Repaint();
    }

    void SetCursor(CursorImage? image)
    {
        if (_dispatcher is null) return;
        _cursor?.Dispose();
        _cursor = null;
        _cursorImage = image;
        if (!_useSystemCursor && image is { Width: > 0, Height: > 0 })
        {
            _cursor = new Bitmap(new PixelSize(image.Width, image.Height), PixelFormat.Bgra8888);
            for (int y = 0; y < image.Height; y++) image.Pixels.AsSpan(y * image.Width * 4, image.Width * 4).CopyTo(_cursor.GetRow(y));
            _cursor.Invalidate();
        }
        Invalidate();
        Repaint();
        ApplySystemCursor();
    }

    /// <summary>
    /// macOS 上把远端的光标交给系统显示。框架在 Mac 上也不支持 cursor:none，自己画会和本机的箭头重叠。
    /// 其他系统由 cursor:none 隐藏本机光标，在 <see cref="Paint"/> 里画远端的。
    /// </summary>
    void ApplySystemCursor()
    {
        if (!_useSystemCursor || _cursorImage is null || _pointer is null) return;
        _dispatcher?.Post(() => // 排在框架处理完这次鼠标事件之后
        {
            if (!OperatingSystem.IsMacOS() || _cursorImage is not { } image || _pointer is null || _frame is null || _surface.Current is not { } element) return;
            float scale = Place(element.GetBoundingClientRect(), _frame, (float)(Root?.Host?.EffectiveRenderScale ?? 1)).Width / _frame.Width;
            if (scale <= 0) return;
            if (_systemCursor?.Matches(image, scale) != true)
            {
                _systemCursor?.Dispose();
                _systemCursor = new MacCursor(image, scale);
            }
            _systemCursor.Apply();
        });
    }

    void Repaint() => (_surface.Current as DrawingSurfaceElement)?.InvalidatePaint();

    /// <summary>
    /// 画面在内容盒里等比缩放并居中。协议要求宽度为偶数，画面可能比内容盒差一两个像素，
    /// 这时按 1:1 显示并对齐到屏幕像素，避免为此整体插值变糊。
    /// </summary>
    static Rect Fit(Rect box, Bitmap frame, float deviceScale)
    {
        float scale = Math.Min(box.Width / frame.Width, box.Height / frame.Height);
        bool exact = Math.Abs(box.Width * deviceScale - frame.Width) <= 2 && Math.Abs(box.Height * deviceScale - frame.Height) <= 2;
        if (exact) scale = 1 / deviceScale;
        float w = frame.Width * scale, h = frame.Height * scale;
        float x = box.X + (box.Width - w) / 2, y = box.Y + (box.Height - h) / 2;
        if (exact) (x, y) = (MathF.Round(x * deviceScale) / deviceScale, MathF.Round(y * deviceScale) / deviceScale);
        return new Rect(x, y, w, h);
    }

    /// <summary>画面放在哪里。原始大小放不下时，鼠标在哪一边就露出哪一边。</summary>
    Rect Place(Rect box, Bitmap frame, float deviceScale)
    {
        if (_actualSize?.Value != true) return Fit(box, frame, deviceScale);
        float w = frame.Width / deviceScale, h = frame.Height / deviceScale;
        return new Rect(Offset(box.X, box.Width, w, _pan.X), Offset(box.Y, box.Height, h, _pan.Y), w, h);

        float Offset(float start, float room, float size, float pan) =>
            MathF.Round((start + (room - size) * (size <= room ? 0.5f : pan)) * deviceScale) / deviceScale;
    }

    /// <summary>鼠标位置决定露出哪一块；最外面一圈就已经到头，不用贴着边。</summary>
    void Pan(Point position)
    {
        if (_actualSize?.Value != true || _surface.Current is not { } element) return;
        const float Margin = 0.05f;
        var box = element.GetBoundingClientRect();
        if (box.Width <= 0 || box.Height <= 0) return;
        var next = new Point(Part((position.X - box.X) / box.Width), Part((position.Y - box.Y) / box.Height));
        if (next == _pan) return;
        _pan = next;
        Repaint();

        static float Part(float value) => Math.Clamp((value - Margin) / (1 - 2 * Margin), 0, 1);
    }

    void Paint(DrawingSurfacePaintContext context)
    {
        var dc = context.DrawingContext;
        dc.FillRect(context.ContentBox, Color.Black);
        if (_frame is null || context.ContentBox.Width <= 0 || context.ContentBox.Height <= 0) return;

        var target = Place(context.ContentBox, _frame, context.Scale);
        // 整数倍放大时用最近邻，文字边缘保持锐利
        float ratio = target.Width / _frame.Width * context.Scale;
        bool crisp = ratio >= 1 && Math.Abs(ratio - MathF.Round(ratio)) < 0.001f;
        dc.DrawImage(_frame, target, crisp ? ImageSampling.Nearest : ImageSampling.Linear);

        if (_cursor is not null && _cursorImage is { } cursor && _pointer is { } p && _surface.Current is { } element)
        {
            var client = element.GetBoundingClientRect();
            float scale = target.Width / _frame.Width;
            dc.DrawImage(_cursor, new Rect(
                context.ContentBox.X + p.X - client.X - cursor.HotspotX * scale,
                context.ContentBox.Y + p.Y - client.Y - cursor.HotspotY * scale,
                cursor.Width * scale, cursor.Height * scale));
        }
    }

    // ---------------------------------------------------------------- 输入

    /// <summary>当前画面的一份副本，PNG 格式；还没有画面时返回 null。</summary>
    public Task<byte[]?> CaptureAsync()
    {
        var source = Session.Framebuffer;
        return Task.Run(() =>
        {
            byte[] pixels;
            int width, height;
            lock (source.Gate) (pixels, width, height) = ([.. source.Pixels], source.Width, source.Height);
            if (width == 0) return null;
            using var bitmap = new Bitmap(new PixelSize(width, height), source.Order == PixelOrder.Bgra ? PixelFormat.Bgra8888 : PixelFormat.Rgba8888);
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255; // 协议里这个字节没有意义
            for (int y = 0; y < height; y++) pixels.AsSpan(y * width * 4, width * 4).CopyTo(bitmap.GetRow(y));
            return PngCodec.Encode(bitmap);
        });
    }

    /// <summary>点一下这个位置，让那里的窗口成为当前窗口，再按 Ctrl+V。</summary>
    public void PasteAt(Point position)
    {
        if (_viewOnly || ToRemote(position) is not var (x, y)) return;
        Session.SendPointer(x, y, RemoteButtons.None);
        Session.SendPointer(x, y, RemoteButtons.Left);
        Session.SendPointer(x, y, RemoteButtons.None);
        KeyInput control = new("ControlLeft", "Control", true), v = new("KeyV", "v", true);
        Session.SendKey(control);
        Session.SendKey(v);
        Session.SendKey(v with { Down = false });
        Session.SendKey(control with { Down = false });
        Focus();
    }

    (int X, int Y)? ToRemote(Point position)
    {
        if (_frame is null || _surface.Current is not { } element) return null;
        var target = Place(element.GetBoundingClientRect(), _frame, (float)(Root?.Host?.EffectiveRenderScale ?? 1));
        if (target.Width <= 0 || target.Height <= 0) return null;
        return ((int)Math.Clamp((position.X - target.X) * _frame.Width / target.Width, 0, _frame.Width - 1),
            (int)Math.Clamp((position.Y - target.Y) * _frame.Height / target.Height, 0, _frame.Height - 1));
    }

    void ForwardPointer(PointerEvent e)
    {
        _pointer = e.Position;
        _buttons = e.Buttons;
        Pan(e.Position);
        // 两边的按钮标志位定义相同
        if (!_viewOnly && ToRemote(e.Position) is var (x, y)) Session.SendPointer(x, y, (RemoteButtons)e.Buttons);
        if (_cursor is not null) Repaint();
        ApplySystemCursor();
    }

    void ReleaseButtons(Point position)
    {
        if (_viewOnly || _buttons == PointerButtons.None) return;
        _buttons = PointerButtons.None;
        if (ToRemote(position) is var (x, y)) Session.SendPointer(x, y, RemoteButtons.None);
    }

    void ForwardWheel(WheelEvent e)
    {
        e.PreventDefault();
        if (_viewOnly) return;
        if (ToRemote(e.Position) is not var (x, y)) return;
        _wheelX += e.DeltaX * WheelUnitsPerPixel;
        _wheelY -= e.DeltaY * WheelUnitsPerPixel; // 协议以向上为正
        int horizontal = (int)_wheelX, vertical = (int)_wheelY;
        _wheelX -= horizontal;
        _wheelY -= vertical;
        if (horizontal != 0 || vertical != 0) Session.SendWheel(x, y, horizontal, vertical);
    }

    void ForwardKey(KeyEvent e, bool down)
    {
        if (_viewOnly) return;
        e.PreventDefault();
        e.StopPropagation();
        _keys.Handle(new KeyInput(e.PhysicalKey.ToString(), e.Key, down));
    }
}
