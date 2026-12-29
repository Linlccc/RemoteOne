using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RemoteOne;

/// <summary>
/// macOS 的保存面板。AwAUI 0.3.32 会对它调用只有打开面板才支持的 setCanChooseFiles:，
/// 引发原生异常让程序退出，所以这里自己打开。
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacSavePanel
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void Completed(nint block, nint response);

    static readonly Completed s_completed = OnCompleted; // 保持引用，原生代码会回调
    static readonly nint s_block = CreateBlock();
    static TaskCompletionSource<string?>? s_pending;
    static nint s_panel;

    /// <summary>在界面线程上调用。取消时返回 null；覆盖已有文件由系统向用户确认。</summary>
    public static Task<string?> PickAsync(string fileName, string extension)
    {
        if (s_pending is not null) return Task.FromResult<string?>(null); // 已经开着一个
        nint panel = ObjC.Send(ObjC.Class("NSSavePanel"), "savePanel");
        if (panel == 0) throw new InvalidOperationException("系统没有打开保存面板");
        s_panel = ObjC.Send(panel, "retain");
        s_pending = new TaskCompletionSource<string?>();
        ObjC.Send(panel, "setNameFieldStringValue:", ObjC.String(fileName));
        nint typeClass = ObjC.Class("UTType"); // 用户删掉扩展名时由系统补上
        nint type = typeClass == 0 ? 0 : ObjC.Send(typeClass, "typeWithFilenameExtension:", ObjC.String(extension));
        if (type != 0) ObjC.Send(panel, "setAllowedContentTypes:", ObjC.Send(ObjC.Class("NSArray"), "arrayWithObject:", type));

        var task = s_pending.Task;
        nint window = ObjC.Send(ObjC.Send(ObjC.Class("NSApplication"), "sharedApplication"), "keyWindow");
        if (window != 0) ObjC.Send(panel, "beginSheetModalForWindow:completionHandler:", window, s_block);
        else ObjC.Send(panel, "beginWithCompletionHandler:", s_block);
        return task;
    }

    static void OnCompleted(nint block, nint response)
    {
        const int Ok = 1; // NSModalResponseOK
        var (pending, panel) = (s_pending, s_panel);
        (s_pending, s_panel) = (null, 0);
        nint url = response == Ok ? ObjC.Send(panel, "URL") : 0;
        string? path = url == 0 ? null : ObjC.Text(ObjC.Send(url, "path"));
        ObjC.Send(panel, "release");
        pending?.TrySetResult(path);
    }

    /// <summary>按 Clang 的 Block ABI 建一个不捕获变量的全局 block，进程内只有一个，不释放。</summary>
    static nint CreateBlock()
    {
        const int IsGlobal = 1 << 28;
        nint size = 4 * nint.Size; // isa、flags 和 reserved、invoke、descriptor
        nint block = Marshal.AllocHGlobal(6 * nint.Size), descriptor = block + size;
        Marshal.WriteIntPtr(block, NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock"));
        Marshal.WriteInt32(block, nint.Size, IsGlobal);
        Marshal.WriteInt32(block, nint.Size + 4, 0);
        Marshal.WriteIntPtr(block, 2 * nint.Size, Marshal.GetFunctionPointerForDelegate(s_completed));
        Marshal.WriteIntPtr(block, 3 * nint.Size, descriptor);
        Marshal.WriteIntPtr(descriptor, 0);
        Marshal.WriteIntPtr(descriptor, nint.Size, size);
        return block;
    }
}
