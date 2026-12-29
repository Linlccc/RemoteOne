using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>
/// 在 macOS 上把远端的光标设成系统光标。它由系统移动，不用跟着鼠标重画整幅画面，所以跟手。
/// 远端隐藏光标时换成透明的，而不是用 NSCursor hide：鼠标移到别处时系统和框架会设置自己的光标，不会一直看不见。
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacCursor : IDisposable
{
    readonly CursorImage _source;
    readonly float _scale;
    nint _cursor;

    /// <param name="scale">远端一个像素在本机占多少逻辑像素。</param>
    public MacCursor(CursorImage source, float scale)
    {
        (_source, _scale) = (source, scale);
        // 远端隐藏光标时尺寸是 0
        bool visible = source is { Width: > 0, Height: > 0 };
        var (width, height, pixels) = visible ? (source.Width, source.Height, source.Pixels) : (1, 1, new byte[4]);
        nint image = CreateImage(pixels, width, height);
        if (image == 0) return;
        nint nsImage = ObjC.Send(ObjC.Send(ObjC.Class("NSImage"), "alloc"), "initWithCGImage:size:", image, width * (double)scale, height * (double)scale);
        CGImageRelease(image);
        if (nsImage == 0) return;
        _cursor = ObjC.Send(ObjC.Send(ObjC.Class("NSCursor"), "alloc"), "initWithImage:hotSpot:", nsImage,
            visible ? source.HotspotX * (double)scale : 0, visible ? source.HotspotY * (double)scale : 0);
        ObjC.Send(nsImage, "release");
    }

    public bool Matches(CursorImage source, float scale) => ReferenceEquals(_source, source) && _scale == scale;

    /// <summary>在界面线程上调用。框架换光标时会盖掉，所以鼠标移动后要重复调用。</summary>
    public void Apply()
    {
        if (_cursor != 0) ObjC.Send(_cursor, "set");
    }

    public void Dispose()
    {
        if (_cursor != 0) ObjC.Send(_cursor, "release"); // 正在使用的由系统持有
        _cursor = 0;
    }

    /// <summary>像素是预乘的 BGRA。返回的图片有自己的一份数据。</summary>
    static nint CreateImage(byte[] pixels, int width, int height)
    {
        const uint PremultipliedFirst = 2, ByteOrder32Little = 2 << 12;
        nint space = CGColorSpaceCreateDeviceRGB();
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            nint context = CGBitmapContextCreate(pin.AddrOfPinnedObject(), (nuint)width, (nuint)height, 8, (nuint)width * 4, space, PremultipliedFirst | ByteOrder32Little);
            if (context == 0) return 0;
            nint image = CGBitmapContextCreateImage(context);
            CGContextRelease(context);
            return image;
        }
        finally
        {
            pin.Free();
            CGColorSpaceRelease(space);
        }
    }

    const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [DllImport(CoreGraphics)]
    private static extern nint CGColorSpaceCreateDeviceRGB();

    [DllImport(CoreGraphics)]
    private static extern void CGColorSpaceRelease(nint space);

    [DllImport(CoreGraphics)]
    private static extern nint CGBitmapContextCreate(nint data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, nint space, uint bitmapInfo);

    [DllImport(CoreGraphics)]
    private static extern nint CGBitmapContextCreateImage(nint context);

    [DllImport(CoreGraphics)]
    private static extern void CGContextRelease(nint context);

    [DllImport(CoreGraphics)]
    private static extern void CGImageRelease(nint image);
}
