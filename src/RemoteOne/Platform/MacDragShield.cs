using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RemoteOne;

/// <summary>
/// 拖动一进入窗口，AwAUI 0.3.32 就把拖放剪贴板上的每种数据都读一遍。“松手后才给文件”的那一种提前读就作废了：
/// 从面板拖出去、路过自己窗口的文件，访达会收不到；从“照片”、“邮件”拖来的也一样。
/// 所以遇到这种拖动时给 AwAUI 一个替身，它只有位置和允许的操作，剪贴板是我们自己的。
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe class MacDragShield
{
    const string Library = "/usr/lib/libobjc.A.dylib", Marker = "application/x-remoteone-promise";

    [StructLayout(LayoutKind.Sequential)]
    struct NSPoint { public double X, Y; }

    static delegate* unmanaged[Cdecl]<nint, nint, nint, nuint> s_entered, s_updated;
    static delegate* unmanaged[Cdecl]<nint, nint, nint, byte> s_perform;
    static nint s_standIn, s_pasteboard, s_sender; // 都只在界面线程上用

    /// <summary>所有窗口的内容视图是同一个类，只需要做一次。</summary>
    public static void Install(nint view)
    {
        if (s_standIn != 0) return;
        nint type = AllocateClass(ObjC.Class("NSObject"), "RemoteOnePromiseDrag", 0);
        AddMethod(type, Selector("draggingPasteboard"), (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint>)&Pasteboard, "@@:");
        AddMethod(type, Selector("draggingSourceOperationMask"), (nint)(delegate* unmanaged[Cdecl]<nint, nint, nuint>)&Mask, "Q@:");
        AddMethod(type, Selector("draggingLocation"), (nint)(delegate* unmanaged[Cdecl]<nint, nint, NSPoint>)&Location, "{CGPoint=dd}@:");
        RegisterClass(type);
        s_standIn = ObjC.Send(ObjC.Send(type, "alloc"), "init"); // 这两个进程内各只有一个，不释放
        s_pasteboard = ObjC.Send(ObjC.Send(ObjC.Class("NSPasteboard"), "pasteboardWithUniqueName"), "retain");
        ObjC.Send(s_pasteboard, "clearContents");
        ObjC.Send(s_pasteboard, "setString:forType:", ObjC.String("1"), ObjC.String(Marker));

        nint window = GetClass(view);
        s_entered = (delegate* unmanaged[Cdecl]<nint, nint, nint, nuint>)ReplaceMethod(window, Selector("draggingEntered:"), (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nuint>)&Entered, "Q@:@");
        s_updated = (delegate* unmanaged[Cdecl]<nint, nint, nint, nuint>)ReplaceMethod(window, Selector("draggingUpdated:"), (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nuint>)&Updated, "Q@:@");
        s_perform = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)ReplaceMethod(window, Selector("performDragOperation:"), (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, byte>)&Perform, "c@:@");
    }

    /// <summary>只看有哪些类型，不读内容。已经有真正的文件时不用管。</summary>
    static nint Shield(nint sender)
    {
        nint pasteboard = ObjC.Send(sender, "draggingPasteboard");
        bool promised = pasteboard != 0
            && ObjC.Send(pasteboard, "availableTypeFromArray:", ObjC.Send(ObjC.Class("NSArray"), "arrayWithObject:", ObjC.String("public.file-url"))) == 0
            && ObjC.Send(pasteboard, "availableTypeFromArray:", ObjC.Send(ObjC.Class("NSFilePromiseReceiver"), "readableDraggedTypes")) != 0;
        s_sender = sender;
        return promised ? s_standIn : sender;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static nuint Entered(nint self, nint selector, nint sender) => s_entered(self, selector, Shield(sender));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static nuint Updated(nint self, nint selector, nint sender) => s_updated(self, selector, Shield(sender));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static byte Perform(nint self, nint selector, nint sender) => s_perform(self, selector, Shield(sender));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static nint Pasteboard(nint self, nint selector) => s_pasteboard;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static nuint Mask(nint self, nint selector) => (nuint)ObjC.Send(s_sender, "draggingSourceOperationMask");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static NSPoint Location(nint self, nint selector) => SendPoint(s_sender, Selector("draggingLocation"));

    [DllImport(Library, EntryPoint = "sel_registerName")]
    private static extern nint Selector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Library, EntryPoint = "object_getClass")]
    private static extern nint GetClass(nint value);

    [DllImport(Library, EntryPoint = "objc_allocateClassPair")]
    private static extern nint AllocateClass(nint parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint extraBytes);

    [DllImport(Library, EntryPoint = "objc_registerClassPair")]
    private static extern void RegisterClass(nint type);

    [DllImport(Library, EntryPoint = "class_addMethod")]
    private static extern byte AddMethod(nint type, nint selector, nint method, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [DllImport(Library, EntryPoint = "class_replaceMethod")]
    private static extern nint ReplaceMethod(nint type, nint selector, nint method, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    private static extern NSPoint SendPoint(nint receiver, nint selector);
}
