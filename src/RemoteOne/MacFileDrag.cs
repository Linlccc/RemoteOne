using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using AwAUI.Platform;
using AwAUI.UI;

namespace RemoteOne;

/// <summary>
/// 把服务器上的文件拖到访达。AwAUI 0.3.32 只能拖本机已有的文件，这里直接用系统的 NSFilePromiseProvider：
/// 拖动时只给文件名，松手后系统才来要内容。
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacFileDrag
{
    const string Library = "/usr/lib/libobjc.A.dylib", SystemLibrary = "/usr/lib/libSystem.B.dylib";
    const nint Copy = 1, Move = 16; // NSDragOperation

    [StructLayout(LayoutKind.Sequential)]
    struct NSPoint { public double X, Y; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate nint OperationMask(nint self, nint selector, nint session, nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void Ended(nint self, nint selector, nint session, double x, double y, nint operation);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate nint FileName(nint self, nint selector, nint provider, nint type);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void Write(nint self, nint selector, nint provider, nint url, nint completed);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void Completed(nint block, nint error);

    // 保持引用，原生代码会回调
    static readonly OperationMask s_mask = (_, _, _, context) => context == 0 ? Copy : Copy | Move; // 0 是别的程序；在自己的窗口之间还可以移动
    static readonly Ended s_ended = OnEnded;
    static readonly FileName s_fileName = (_, _, provider, _) => ObjC.String(Find(provider)?.Name ?? "file");
    static readonly Write s_write = OnWrite;
    static readonly nint s_source = CreateSource();

    /// <summary>还没被取走的文件。松手后系统才来要，那时可能已经开始了下一次拖动，所以按编号记着。</summary>
    static readonly Dictionary<string, DraggedFile> s_files = [];
    static List<string> s_current = [];
    static TaskCompletionSource<DragDropEffects>? s_ending;
    static long s_nextId;

    /// <summary>在界面线程上、处理鼠标拖动事件时调用；拖完时完成。</summary>
    public static Task<DragDropEffects> StartAsync(IReadOnlyList<DraggedFile> files, Element from)
    {
        var ending = new TaskCompletionSource<DragDropEffects>();
        s_ending?.TrySetResult(DragDropEffects.None);
        s_ending = ending;
        if (!Start(files)) ending.TrySetResult(DragDropEffects.None);
        return ending.Task;
    }

    static bool Start(IReadOnlyList<DraggedFile> files)
    {
        const int LeftMouseDragged = 6;
        nint mouse = ObjC.Send(ObjC.Send(ObjC.Class("NSApplication"), "sharedApplication"), "currentEvent");
        // 事件不对时系统会抛原生异常，让程序退出
        if (files.Count == 0 || mouse == 0 || ObjC.Send(mouse, "type") != LeftMouseDragged) return false;
        nint window = ObjC.Send(mouse, "window"), view = window == 0 ? 0 : ObjC.Send(window, "contentView");
        if (view == 0) return false;

        var at = SendPoint(mouse, Selector("locationInWindow"));
        nint items = ObjC.Send(ObjC.Class("NSMutableArray"), "array"), workspace = ObjC.Send(ObjC.Class("NSWorkspace"), "sharedWorkspace");
        s_current = [];
        foreach (var file in files)
        {
            string id = (++s_nextId).ToString();
            s_files[id] = file;
            s_current.Add(id);
            nint provider = ObjC.Send(ObjC.Send(ObjC.Class("NSFilePromiseProvider"), "alloc"), "initWithFileType:delegate:",
                ObjC.String(file.IsDirectory ? "public.folder" : "public.data"), s_source);
            ObjC.Send(provider, "setUserInfo:", ObjC.String(id));
            nint item = ObjC.Send(ObjC.Send(ObjC.Class("NSDraggingItem"), "alloc"), "initWithPasteboardWriter:", provider);
            nint icon = ObjC.Send(workspace, "iconForFileType:", ObjC.String(file.IsDirectory ? "public.folder" : Path.GetExtension(file.Name)));
            double offset = 4 * Math.Min(s_current.Count - 1, 4); // 多个时错开一点
            SendFrame(item, Selector("setDraggingFrame:contents:"), at.X - 16 + offset, at.Y - 16 - offset, 32, 32, icon);
            ObjC.Send(items, "addObject:", item);
            ObjC.Send(item, "release");
            ObjC.Send(provider, "release");
        }
        return Send(view, Selector("beginDraggingSessionWithItems:event:source:"), items, mouse, s_source) != 0;
    }

    static DraggedFile? Find(nint provider) => s_files.GetValueOrDefault(ObjC.Text(ObjC.Send(provider, "userInfo")) ?? "");

    static void OnEnded(nint self, nint selector, nint session, double x, double y, nint operation)
    {
        if (operation == 0) foreach (string id in s_current) s_files.Remove(id); // 没有放到能接收的地方
        s_ending?.TrySetResult(operation == Move ? DragDropEffects.Move : operation == 0 ? DragDropEffects.None : DragDropEffects.Copy);
    }

    /// <summary>系统在界面线程上调用。异常不能传回原生代码，否则程序会退出。</summary>
    static async void OnWrite(nint self, nint selector, nint provider, nint url, nint completed)
    {
        nint block = BlockCopy(completed);
        bool ok = false;
        try
        {
            string id = ObjC.Text(ObjC.Send(provider, "userInfo")) ?? "", path = ObjC.Text(ObjC.Send(url, "path")) ?? "";
            ok = s_files.Remove(id, out var file) && path.Length > 0 && await file.WriteAsync(path);
        }
        catch (Exception) { } // 原因已经显示在传输列表里
        // 失败时报“用户已取消”：访达不再另外弹窗
        nint error = ok ? 0 : Send(ObjC.Class("NSError"), Selector("errorWithDomain:code:userInfo:"), ObjC.String("NSCocoaErrorDomain"), 3072, 0);
        Marshal.GetDelegateForFunctionPointer<Completed>(Marshal.ReadIntPtr(block, 2 * nint.Size))(block, error);
        BlockRelease(block);
    }

    static nint CreateSource()
    {
        nint type = AllocateClass(ObjC.Class("NSObject"), "RemoteOneFileDragSource", 0);
        foreach (string name in (string[])["NSDraggingSource", "NSFilePromiseProviderDelegate"])
            if (GetProtocol(name) is not 0 and var protocol) AddProtocol(type, protocol);
        Add("draggingSession:sourceOperationMaskForDraggingContext:", s_mask, "Q@:@q");
        Add("draggingSession:endedAtPoint:operation:", s_ended, "v@:@{CGPoint=dd}Q");
        Add("filePromiseProvider:fileNameForType:", s_fileName, "@@:@@");
        Add("filePromiseProvider:writePromiseToURL:completionHandler:", s_write, "v@:@@@?");
        RegisterClass(type);
        return ObjC.Send(ObjC.Send(type, "alloc"), "init"); // 进程内只有一个，不释放

        void Add<T>(string selector, T method, string types) where T : Delegate =>
            AddMethod(type, Selector(selector), Marshal.GetFunctionPointerForDelegate(method), types);
    }

    [DllImport(Library, EntryPoint = "sel_registerName")]
    private static extern nint Selector([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Library, EntryPoint = "objc_allocateClassPair")]
    private static extern nint AllocateClass(nint parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint extraBytes);

    [DllImport(Library, EntryPoint = "objc_registerClassPair")]
    private static extern void RegisterClass(nint type);

    [DllImport(Library, EntryPoint = "objc_getProtocol")]
    private static extern nint GetProtocol([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Library, EntryPoint = "class_addProtocol")]
    private static extern byte AddProtocol(nint type, nint protocol);

    [DllImport(Library, EntryPoint = "class_addMethod")]
    private static extern byte AddMethod(nint type, nint selector, nint method, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector, nint first, nint second, nint third);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    private static extern NSPoint SendPoint(nint receiver, nint selector);

    [DllImport(Library, EntryPoint = "objc_msgSend")]
    private static extern nint SendFrame(nint receiver, nint selector, double x, double y, double width, double height, nint contents);

    [DllImport(SystemLibrary, EntryPoint = "_Block_copy")]
    private static extern nint BlockCopy(nint block);

    [DllImport(SystemLibrary, EntryPoint = "_Block_release")]
    private static extern void BlockRelease(nint block);
}
