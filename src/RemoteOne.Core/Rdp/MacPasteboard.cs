using System.Runtime.InteropServices;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// 判断 macOS 的剪贴板是不是刚刚变化。程序复制时先清空再写入，IronRDP 如果正好在中间读取，
/// 就会告诉远端“剪贴板是空的”，之后也不再更正；所以刚变化时先等一等，等对方写完再读。
/// </summary>
internal sealed partial class MacPasteboard
{
    const string ObjC = "/usr/lib/libobjc.A.dylib";

    static readonly nint s_changeCount = Selector("changeCount");

    // generalPasteboard 在进程里只有一个，不需要保留引用
    readonly nint _pasteboard = Send(Class("NSPasteboard"), Selector("generalPasteboard"));
    nint _seen;

    public MacPasteboard() => _seen = Send(_pasteboard, s_changeCount);

    /// <summary>从上一次调用以来剪贴板有没有变化。</summary>
    public bool JustChanged()
    {
        nint count = Send(_pasteboard, s_changeCount);
        bool changed = count != _seen;
        _seen = count;
        return changed;
    }

    [LibraryImport(ObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Class(string name);

    [LibraryImport(ObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector);
}
