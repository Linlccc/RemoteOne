using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using AwAUI.Platform;
using AwAUI.UI;

namespace RemoteOne;

[GeneratedComInterface, Guid("00000122-0000-0000-C000-000000000046")]
internal unsafe partial interface IDropTarget
{
    [PreserveSig] int DragEnter(nint data, uint keys, ScreenPoint at, uint* effect);
    [PreserveSig] int DragOver(uint keys, ScreenPoint at, uint* effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(nint data, uint keys, ScreenPoint at, uint* effect);
}

/// <summary>
/// 接收 Windows 上还没存成文件的内容，例如从 Outlook 拖来的附件。
/// 框架的接收者不读这种格式，也不把原始数据交出来，所以在它前面加一层：记下正在拖的数据，再原样转给它。
/// </summary>
[GeneratedComClass, SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsDropTarget : IDropTarget, IDisposable
{
    nint _next;

    WindowsDropTarget(nint next)
    {
        _next = next;
        Marshal.AddRef(next);
    }

    /// <summary>
    /// 在界面线程上调用，返回值释放后停止。框架在窗口第一次画完之后才登记自己的接收者，所以要等它；
    /// 一直等不到时就不接收这类内容，其他拖放不受影响。
    /// </summary>
    public static IDisposable? Attach(UIHost host)
    {
        if (host.Window.TryGetPlatformHandle() is not { Handle: not 0 and var window } || host.Dispatcher is not { } dispatcher) return null;
        return new Attachment(window, dispatcher);
    }

    sealed class Attachment : IDisposable
    {
        const int MaxTries = 40;
        static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

        readonly Timer _timer;
        WindowsDropTarget? _target;
        int _tries;
        bool _done;

        public Attachment(nint window, AwAUI.Threading.IDispatcher dispatcher)
        {
            _timer = new(_ => dispatcher.Post(() =>
            {
                if (_done) return;
                _target = WindowsDropTarget.Attach(window);
                if (_target is not null || ++_tries >= MaxTries) Finish();
            }), null, Interval, Interval);
        }

        void Finish()
        {
            _done = true;
            _timer.Dispose();
        }

        public void Dispose()
        {
            Finish();
            _target?.Dispose();
        }
    }

    internal static WindowsDropTarget? Attach(nint window)
    {
        nint next = Ole.GetProperty(window, "OleDropTargetInterface"); // 系统把登记的接收者放在这个窗口属性里
        if (next == 0) return null;
        var target = new WindowsDropTarget(next);
        void* pointer = ComInterfaceMarshaller<IDropTarget>.ConvertToUnmanaged(target);
        try
        {
            if (Ole.RevokeDragDrop(window) == OleResult.Ok && Ole.RegisterDragDrop(window, (nint)pointer) == OleResult.Ok)
            {
                PromisedFiles.Source ??= new Source();
                return target;
            }
            Ole.RegisterDragDrop(window, next); // 恢复原样
            target.Dispose();
            return null;
        }
        finally { ComInterfaceMarshaller<IDropTarget>.Free(pointer); }
    }

    public int DragEnter(nint data, uint keys, ScreenPoint at, uint* effect)
    {
        Source.Hold(data);
        return _next == 0 ? Refuse(effect) : ((delegate* unmanaged[Stdcall]<nint, nint, uint, ScreenPoint, uint*, int>)Ole.Method(_next, 3))(_next, data, keys, at, effect);
    }

    public int DragOver(uint keys, ScreenPoint at, uint* effect) =>
        _next == 0 ? Refuse(effect) : ((delegate* unmanaged[Stdcall]<nint, uint, ScreenPoint, uint*, int>)Ole.Method(_next, 4))(_next, keys, at, effect);

    public int DragLeave()
    {
        Source.Hold(0);
        return _next == 0 ? OleResult.Ok : ((delegate* unmanaged[Stdcall]<nint, int>)Ole.Method(_next, 5))(_next);
    }

    public int Drop(nint data, uint keys, ScreenPoint at, uint* effect)
    {
        Source.Hold(data);
        try { return _next == 0 ? Refuse(effect) : ((delegate* unmanaged[Stdcall]<nint, nint, uint, ScreenPoint, uint*, int>)Ole.Method(_next, 6))(_next, data, keys, at, effect); }
        finally { Source.Hold(0); }
    }

    static int Refuse(uint* effect)
    {
        *effect = 0;
        return OleResult.Ok;
    }

    /// <summary>窗口关闭时调用；登记由框架自己撤销。</summary>
    public void Dispose()
    {
        if (_next != 0) Marshal.Release(_next);
        _next = 0;
    }

    sealed class Source : PromisedFiles.ISource
    {
        static nint s_data;
        static List<OleFile>? s_files;

        public static void Hold(nint data)
        {
            if (data != 0) Marshal.AddRef(data);
            if (s_data != 0) Marshal.Release(s_data);
            (s_data, s_files) = (data, null);
        }

        static List<OleFile> Files => s_files ??= s_data == 0 ? [] : ReadList(s_data);

        public int Count(DataTransfer data) => Files.Count(f => !f.Path.Contains('/')); // 文件夹算一个

        /// <summary>数据只在放下的调用里有效，所以在这里读完。</summary>
        public Task<List<string>> ReceiveAsync(string directory) => Task.FromResult(Receive(s_data, Files, directory));
    }

    internal static List<OleFile> ReadList(nint data)
    {
        FormatEtc format = Ole.Format(Ole.FileList, OleResult.Memory);
        StorageMedium medium;
        if (Get(data, &format, &medium) != OleResult.Ok) return [];
        try { return medium.Kind == OleResult.Memory ? OleFileList.Read(Ole.FromMemory(medium.Content)) : []; }
        finally { Ole.ReleaseStgMedium(&medium); }
    }

    static int Get(nint data, FormatEtc* format, StorageMedium* medium)
    {
        *medium = default;
        return ((delegate* unmanaged[Stdcall]<nint, FormatEtc*, StorageMedium*, int>)Ole.Method(data, 3))(data, format, medium);
    }

    /// <summary>全部写进文件夹，返回最外面一层的各个文件和文件夹。</summary>
    internal static List<string> Receive(nint data, List<OleFile> files, string directory)
    {
        if (data == 0 || files.Count == 0) throw new IOException("对方没有给出文件");
        for (int i = 0; i < files.Count; i++)
        {
            string path = Path.Combine([directory, .. files[i].Path.Split('/')]);
            if (files[i].IsDirectory) { Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            FormatEtc format = Ole.Format(Ole.FileContents, OleResult.Memory | OleResult.Stream, i);
            StorageMedium medium;
            if (Get(data, &format, &medium) != OleResult.Ok) throw new IOException($"取不到“{files[i].Path}”的内容");
            try
            {
                using var file = File.Create(path);
                if (medium.Kind == OleResult.Stream) OleReadStream.ReadAll(medium.Content, file);
                else if (medium.Kind == OleResult.Memory)
                {
                    byte[] bytes = Ole.FromMemory(medium.Content);
                    file.Write(bytes, 0, files[i].Size > 0 ? (int)Math.Min(files[i].Size, bytes.Length) : bytes.Length); // 分到的内存可能比内容大
                }
                else throw new IOException($"“{files[i].Path}”的格式不支持");
            }
            finally { Ole.ReleaseStgMedium(&medium); }
        }
        return [.. files.Select(f => f.Path.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).Select(n => Path.Combine(directory, n))];
    }
}
