using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RemoteOne;

/// <summary>
/// 调用 macOS 系统接口的最小封装，只用于绕过 AwAUI 的缺陷。
/// 原生异常无法在 C# 里捕获，会直接终止进程，所以只能调用对象确实支持的方法。
/// </summary>
[SupportedOSPlatform("macos")]
internal static class ObjC
{
    const string Library = "/usr/lib/libobjc.A.dylib";

    public static nint Send(nint receiver, string selector) => Send(receiver, GetSelector(selector));
    public static nint Send(nint receiver, string selector, nint argument) => Send(receiver, GetSelector(selector), argument);
    public static nint Send(nint receiver, string selector, nint first, nint second) => Send(receiver, GetSelector(selector), first, second);

    public static nint Send(nint receiver, string selector, nint argument, double x, double y) => Send(receiver, GetSelector(selector), argument, x, y);

    public static nint Send(nint receiver, string selector, nint first, nint second, nint third, nint fourth) =>
        Send(receiver, GetSelector(selector), first, second, third, fourth);

    /// <summary>返回的 NSString 由系统的自动释放池管理，只在当前调用里使用。</summary>
    public static nint String(string value)
    {
        nint utf8 = Marshal.StringToCoTaskMemUTF8(value);
        try { return Send(Class("NSString"), "stringWithUTF8String:", utf8); }
        finally { Marshal.FreeCoTaskMem(utf8); }
    }

    public static string? Text(nint nsString) => Marshal.PtrToStringUTF8(Send(nsString, "UTF8String"));

    [DllImport(Library, EntryPoint = "objc_getClass")]
    public static extern nint Class([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Library, EntryPoint = "sel_registerName")]
    private static extern nint GetSelector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector, nint argument);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector, nint first, nint second);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector, nint first, nint second, nint third, nint fourth);

    /// <summary>NSPoint 这样的两个 double 的结构和分开传两个 double 的传法相同。</summary>
    [DllImport(Library, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector, nint argument, double x, double y);
}
