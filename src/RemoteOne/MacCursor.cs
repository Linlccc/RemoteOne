using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RemoteOne;

/// <summary>
/// 在 macOS 上隐藏本机光标。AwAUI 0.3.32 在 Mac 上不支持 cursor:none，会显示箭头，和远端的光标重叠成两个。
/// 换成透明光标而不是用 NSCursor hide：鼠标移到别处时系统和框架会设置自己的光标，不会一直看不见。
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacCursor
{
    static nint s_transparent;

    /// <summary>在界面线程上调用。框架换光标时会盖掉，所以要在鼠标移动后重复调用。</summary>
    public static void Hide()
    {
        if (s_transparent == 0) s_transparent = Create();
        if (s_transparent != 0) ObjC.Send(s_transparent, "set");
    }

    static nint Create()
    {
        byte[] png = // 1×1 的全透明图片
             Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGNgAAIAAAUAAXpeqz8AAAAASUVORK5CYII=");
        nint buffer = Marshal.AllocHGlobal(png.Length);
        Marshal.Copy(png, 0, buffer, png.Length);
        nint data = ObjC.Send(ObjC.Class("NSData"), "dataWithBytes:length:", buffer, png.Length); // 会复制一份
        Marshal.FreeHGlobal(buffer);
        nint image = ObjC.Send(ObjC.Send(ObjC.Class("NSImage"), "alloc"), "initWithData:", data);
        return image == 0 ? 0 : ObjC.Send(ObjC.Send(ObjC.Class("NSCursor"), "alloc"), "initWithImage:hotSpot:", image, 0d, 0d);
    }
}
