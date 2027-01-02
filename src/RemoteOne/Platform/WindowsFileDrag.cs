using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using AwAUI.Platform;
using AwAUI.UI;

namespace RemoteOne;

[GeneratedComInterface, Guid("00000121-0000-0000-C000-000000000046")]
internal partial interface IDropSource
{
    [PreserveSig] int QueryContinueDrag(int escaped, uint keys);
    [PreserveSig] int GiveFeedback(uint effect);
}

[GeneratedComClass]
internal sealed partial class OleDropSource : IDropSource
{
    public int QueryContinueDrag(int escaped, uint keys)
    {
        const int Drop = 0x40100, Cancel = 0x40101;
        const uint Buttons = 0x13; // 左、右、中键
        return escaped != 0 ? Cancel : (keys & Buttons) == 0 ? Drop : OleResult.Ok;
    }

    public int GiveFeedback(uint effect) => 0x40102; // 用系统默认的指针
}

/// <summary>把服务器上的文件拖到资源管理器等程序：松手后对方来读内容，那时才下载。</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class WindowsFileDrag
{
    /// <summary>在界面线程上调用。系统在拖完之前不会返回，期间照常处理窗口消息。</summary>
    public static Task<DragDropEffects> StartAsync(IReadOnlyList<DraggedFile> files, Element from)
    {
        const uint Copy = 1, Move = 2;
        using var data = new OleFilesObject(files);
        void* dataPointer = ComInterfaceMarshaller<IDataObject>.ConvertToUnmanaged(data), source = ComInterfaceMarshaller<IDropSource>.ConvertToUnmanaged(new OleDropSource());
        try
        {
            uint effect = 0;
            Marshal.ThrowExceptionForHR(Ole.DoDragDrop((nint)dataPointer, (nint)source, Copy | Move, &effect)); // 只有自己的窗口会真的移动
            return Task.FromResult((effect & Move) != 0 ? DragDropEffects.Move : (effect & Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.None);
        }
        finally
        {
            ComInterfaceMarshaller<IDataObject>.Free(dataPointer);
            ComInterfaceMarshaller<IDropSource>.Free(source);
        }
    }
}

[GeneratedComClass, SupportedOSPlatform("windows")]
internal sealed partial class OleFilesObject(IReadOnlyList<DraggedFile> files) : IDataObject, IDisposable
{
    readonly List<OleReadStream> _opened = [];

    // 拖起来就开始列，松手时多半已经列好
    readonly Task<List<DraggedContent>> _contents = Task.Run(async () =>
    {
        List<DraggedContent> all = [];
        foreach (var file in files) all.AddRange(await file.ListAsync());
        return all;
    });

    static readonly FormatEtc[] s_formats =
    [
        Ole.Format(Ole.FileList, OleResult.Memory), Ole.Format(Ole.FileContents, OleResult.Stream), Ole.Format(Ole.PreferredEffect, OleResult.Memory),
    ];

    public unsafe int QueryGetData(FormatEtc* format)
    {
        foreach (var known in s_formats)
            if (known.Format == format->Format && (known.Medium & format->Medium) != 0) return OleResult.Ok;
        return OleResult.BadFormat;
    }

    public unsafe int GetData(FormatEtc* format, StorageMedium* medium)
    {
        *medium = default;
        if (QueryGetData(format) != OleResult.Ok) return OleResult.BadFormat;
        try
        {
            if (format->Format == Ole.PreferredEffect) *medium = new() { Kind = OleResult.Memory, Content = Ole.ToMemory([1, 0, 0, 0]) }; // 复制
            else
            {
                var contents = _contents.GetAwaiter().GetResult();
                if (format->Format == Ole.FileList)
                    *medium = new() { Kind = OleResult.Memory, Content = Ole.ToMemory(OleFileList.Write([.. contents.Select(c => new OleFile(c.Path, c.IsDirectory, c.Size, c.Modified))])) };
                else
                {
                    if (format->Index < 0 || format->Index >= contents.Count || contents[format->Index] is not { Open: { } open } content) return OleResult.BadFormat;
                    var stream = new OleReadStream(open(), content.Size);
                    _opened.Add(stream);
                    *medium = new() { Kind = OleResult.Stream, Content = (nint)ComInterfaceMarshaller<IStream>.ConvertToUnmanaged(stream) };
                }
            }
            return OleResult.Ok;
        }
        catch (Exception) { return OleResult.Failed; } // 异常不能传回对方的程序
    }

    public unsafe int EnumFormatEtc(uint direction, nint* formats)
    {
        const uint Get = 1;
        *formats = 0;
        if (direction != Get) return OleResult.NotImplemented;
        fixed (FormatEtc* first = s_formats) return Ole.SHCreateStdEnumFmtEtc((uint)s_formats.Length, first, formats);
    }

    public unsafe int GetCanonicalFormatEtc(FormatEtc* format, FormatEtc* result)
    {
        *result = *format;
        result->Device = 0;
        return 0x40130; // DATA_S_SAMEFORMATETC
    }

    public unsafe int GetDataHere(FormatEtc* format, StorageMedium* medium) => OleResult.NotImplemented;
    public unsafe int SetData(FormatEtc* format, StorageMedium* medium, int release) => OleResult.NotImplemented;
    public unsafe int DAdvise(FormatEtc* format, uint flags, nint sink, uint* connection) => OleResult.NoAdvise;
    public int DUnadvise(uint connection) => OleResult.NoAdvise;
    public unsafe int EnumDAdvise(nint* connections) => OleResult.NoAdvise;

    /// <summary>对方没读完就放弃的，不再下载。</summary>
    public void Dispose()
    {
        foreach (var stream in _opened) stream.Dispose();
    }
}
