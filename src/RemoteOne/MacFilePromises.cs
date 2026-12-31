using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using AwAUI.Platform;
using AwAUI.UI;

namespace RemoteOne;

/// <summary>
/// 接收 macOS 上还没存成文件的内容，例如从“照片”、“邮件”拖来的。AwAUI 0.3.32 不登记这类拖放，也不读取它们。
/// 对方只在拖动的剪贴板上写着“可以给你文件”，放下后由系统通知它写到指定的文件夹。
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed unsafe class MacFilePromises : PromisedFiles.ISource
{
    static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    [StructLayout(LayoutKind.Sequential)]
    struct Block { public nint Isa; public int Flags, Reserved; public delegate* unmanaged[Cdecl]<nint, nint, nint, void> Invoke; public nint Descriptor; }

    sealed class Receiving
    {
        public required int Expected;
        public readonly List<string> Paths = [];
        public string? Error;
        public readonly TaskCompletionSource<List<string>> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    static readonly nint s_reader = CreateReader();
    static Receiving? s_current; // 回调在界面线程上，而且一次只收一批

    DataTransfer? _seen;
    int _count;

    /// <summary>让窗口也接受这类拖放。</summary>
    public static void Accept(UIHost host)
    {
        if (host.Window.TryGetPlatformHandle() is not { Handle: not 0 and var window }) return;
        PromisedFiles.Source ??= new MacFilePromises();
        nint view = ObjC.Send(window, "contentView");
        if (view == 0) return;
        MacDragShield.Install(view);
        nint types = ObjC.Send(ObjC.Class("NSMutableArray"), "array");
        ObjC.Send(types, "addObjectsFromArray:", ObjC.Send(view, "registeredDraggedTypes")); // 登记会换掉原来的，要一起写上
        ObjC.Send(types, "addObjectsFromArray:", ObjC.Send(ObjC.Class("NSFilePromiseReceiver"), "readableDraggedTypes"));
        ObjC.Send(view, "registerForDraggedTypes:", types);
    }

    static nint Receivers()
    {
        nint pasteboard = ObjC.Send(ObjC.Class("NSPasteboard"), "pasteboardWithName:", ObjC.String("Apple CFPasteboard drag"));
        return ObjC.Send(pasteboard, "readObjectsForClasses:options:", ObjC.Send(ObjC.Class("NSArray"), "arrayWithObject:", ObjC.Class("NSFilePromiseReceiver")), 0);
    }

    static nint CountOf(nint array) => array == 0 ? 0 : ObjC.Send(array, "count");

    public int Count(DataTransfer data)
    {
        if (ReferenceEquals(data, _seen)) return _count; // 拖动时每移动一下都会问
        _seen = data;
        return _count = (int)CountOf(Receivers());
    }

    public Task<List<string>> ReceiveAsync(string directory)
    {
        nint receivers = Receivers(), count = CountOf(receivers);
        if (count == 0) throw new IOException("对方没有给出文件");
        s_current?.Done.TrySetException(new IOException("又拖进来了别的文件"));
        var receiving = s_current = new Receiving { Expected = 0 };
        for (nint i = 0; i < count; i++)
            receiving.Expected += (int)Math.Max(1, CountOf(ObjC.Send(ObjC.Send(receivers, "objectAtIndex:", i), "fileTypes")));
        nint destination = ObjC.Send(ObjC.Class("NSURL"), "fileURLWithPath:", ObjC.String(directory)), queue = ObjC.Send(ObjC.Class("NSOperationQueue"), "mainQueue");
        for (nint i = 0; i < count; i++)
            ObjC.Send(ObjC.Send(receivers, "objectAtIndex:", i), "receivePromisedFilesAtDestination:options:operationQueue:reader:",
                destination, ObjC.Send(ObjC.Class("NSDictionary"), "dictionary"), queue, s_reader);
        return receiving.Done.Task.WaitAsync(Timeout);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnFile(nint block, nint url, nint error)
    {
        try
        {
            if (s_current is not { } receiving) return;
            string path = url == 0 ? "" : ObjC.Text(ObjC.Send(url, "path")) ?? "";
            if (error == 0 && path.Length > 0) receiving.Paths.Add(path);
            else receiving.Error = error == 0 ? "没有写出文件" : ObjC.Text(ObjC.Send(error, "localizedDescription"));
            if (--receiving.Expected > 0) return;
            s_current = null;
            if (receiving.Paths.Count > 0) receiving.Done.TrySetResult(receiving.Paths);
            else receiving.Done.TrySetException(new IOException(receiving.Error));
        }
        catch (Exception) { } // 异常不能传回原生代码
    }

    /// <summary>没有捕获任何变量的 Objective-C 块，进程内只有一个。</summary>
    static nint CreateReader()
    {
        const int Global = 1 << 28;
        nint* descriptor = (nint*)NativeMemory.AllocZeroed((nuint)(2 * sizeof(nint)));
        descriptor[1] = sizeof(Block);
        var block = (Block*)NativeMemory.AllocZeroed((nuint)sizeof(Block));
        *block = new()
        {
            Isa = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock"),
            Flags = Global,
            Invoke = &OnFile,
            Descriptor = (nint)descriptor,
        };
        return (nint)block;
    }
}
