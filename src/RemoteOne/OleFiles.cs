using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using System.Text;

namespace RemoteOne;

// Windows 拖放里“还没存成文件的内容”的格式：一张清单（文件名、大小），加上按序号取的每个文件的内容。
// AwAUI 0.3.32 只认识已经在本机的文件，所以自己实现。

[StructLayout(LayoutKind.Sequential)]
internal struct FormatEtc
{
    public ushort Format;
    public nint Device;
    public uint Aspect;
    public int Index;
    public uint Medium;
}

/// <summary>交出去的数据：一块内存、一个数据流等，由 <see cref="Kind"/> 决定。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct StorageMedium
{
    public uint Kind;
    public nint Content;
    public nint Owner;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ScreenPoint { public int X, Y; }

[GeneratedComInterface, Guid("0000010e-0000-0000-C000-000000000046")]
internal unsafe partial interface IDataObject
{
    [PreserveSig] int GetData(FormatEtc* format, StorageMedium* medium);
    [PreserveSig] int GetDataHere(FormatEtc* format, StorageMedium* medium);
    [PreserveSig] int QueryGetData(FormatEtc* format);
    [PreserveSig] int GetCanonicalFormatEtc(FormatEtc* format, FormatEtc* result);
    [PreserveSig] int SetData(FormatEtc* format, StorageMedium* medium, int release);
    [PreserveSig] int EnumFormatEtc(uint direction, nint* formats);
    [PreserveSig] int DAdvise(FormatEtc* format, uint flags, nint sink, uint* connection);
    [PreserveSig] int DUnadvise(uint connection);
    [PreserveSig] int EnumDAdvise(nint* connections);
}

[GeneratedComInterface, Guid("0c733a30-2a1c-11ce-ade5-00aa0044773d")]
internal unsafe partial interface ISequentialStream
{
    [PreserveSig] int Read(byte* buffer, uint count, uint* read);
    [PreserveSig] int Write(byte* buffer, uint count, uint* written);
}

[GeneratedComInterface, Guid("0000000c-0000-0000-C000-000000000046")]
internal unsafe partial interface IStream : ISequentialStream
{
    [PreserveSig] int Seek(long move, uint origin, ulong* position);
    [PreserveSig] int SetSize(ulong size);
    [PreserveSig] int CopyTo(nint to, ulong count, ulong* read, ulong* written);
    [PreserveSig] int Commit(uint flags);
    [PreserveSig] int Revert();
    [PreserveSig] int LockRegion(ulong offset, ulong count, uint kind);
    [PreserveSig] int UnlockRegion(ulong offset, ulong count, uint kind);
    [PreserveSig] int Stat(StreamStat* stat, uint flags);
    [PreserveSig] int Clone(nint* stream);
}

[StructLayout(LayoutKind.Sequential)]
internal struct StreamStat
{
    public nint Name;
    public uint Type;
    public ulong Size;
    public long Modified, Created, Accessed;
    public uint Mode, Locks;
    public Guid Class;
    public uint State, Reserved;
}

internal static class OleResult
{
    public const int Ok = 0, False = 1, Failed = unchecked((int)0x80004005), NotImplemented = unchecked((int)0x80004001),
        BadFormat = unchecked((int)0x80040064), NoAdvise = unchecked((int)0x80040003),
        InvalidFunction = unchecked((int)0x80030001), ReadFault = unchecked((int)0x8003001E);

    public const uint Memory = 1, Stream = 4; // TYMED
}

/// <summary>边下载边给别的程序读的数据流，只能从头读到尾。</summary>
[GeneratedComClass]
internal sealed unsafe partial class OleReadStream(Stream source, long size) : IStream, IDisposable
{
    long _position;
    bool _ended;

    public int Read(byte* buffer, uint count, uint* read)
    {
        uint total = 0;
        try
        {
            // 没读满就返回会被当成文件到头了
            while (total < count && !_ended)
            {
                int got = source.Read(new Span<byte>(buffer + total, (int)Math.Min(count - total, int.MaxValue)));
                if (got == 0) Dispose();
                total += (uint)got;
            }
            if (_ended && _position + total < size) return OleResult.ReadFault; // 中途断了，不能当成完整的文件
            return total == count ? OleResult.Ok : OleResult.False;
        }
        catch (Exception) { return OleResult.ReadFault; }
        finally
        {
            _position += total;
            if (read is not null) *read = total;
        }
    }

    public int Seek(long move, uint origin, ulong* position)
    {
        const uint Current = 1, End = 2;
        long target = origin == End ? size + move : origin == Current ? _position + move : move;
        if (target != _position) return OleResult.InvalidFunction;
        if (position is not null) *position = (ulong)_position;
        return OleResult.Ok;
    }

    public int Stat(StreamStat* stat, uint flags)
    {
        const uint IsStream = 2;
        *stat = new() { Type = IsStream, Size = (ulong)size };
        return OleResult.Ok;
    }

    public int Write(byte* buffer, uint count, uint* written) => OleResult.InvalidFunction;
    public int SetSize(ulong size) => OleResult.InvalidFunction;
    public int CopyTo(nint to, ulong count, ulong* read, ulong* written) => OleResult.NotImplemented;
    public int Commit(uint flags) => OleResult.Ok;
    public int Revert() => OleResult.InvalidFunction;
    public int LockRegion(ulong offset, ulong count, uint kind) => OleResult.InvalidFunction;
    public int UnlockRegion(ulong offset, ulong count, uint kind) => OleResult.InvalidFunction;
    public int Clone(nint* stream) => OleResult.NotImplemented;

    public void Dispose()
    {
        _ended = true;
        source.Dispose();
    }

    /// <summary>读完别的程序给的数据流。</summary>
    internal static void ReadAll(nint stream, Stream to)
    {
        var buffer = new byte[128 << 10];
        while (true)
        {
            uint read = 0;
            int result;
            fixed (byte* first = buffer)
                result = ((delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)(*(nint**)stream)[3])(stream, first, (uint)buffer.Length, &read);
            if (result < 0) throw new IOException("对方中途停止提供内容");
            to.Write(buffer, 0, (int)read);
            if (read == 0 || result == OleResult.False) return;
        }
    }
}

/// <summary>清单里的一项，<paramref name="Path"/> 用 / 隔开。</summary>
internal readonly record struct OleFile(string Path, bool IsDirectory, long Size, DateTime Modified);

/// <summary>FILEGROUPDESCRIPTORW：4 字节的个数，后面是每项 592 字节。</summary>
internal static class OleFileList
{
    const int Header = 4, ItemSize = 592, AttributesAt = 36, ModifiedAt = 56, SizeHighAt = 64, SizeLowAt = 68, NameAt = 72, MaxName = 260;
    const uint HasAttributes = 0x4, HasModified = 0x20, HasSize = 0x40, ShowProgress = 0x4000, IsUnicode = 0x80000000;
    const uint Directory = 0x10, Normal = 0x80;

    public static byte[] Write(IReadOnlyList<OleFile> files)
    {
        var bytes = new byte[Header + files.Count * ItemSize];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, files.Count);
        for (int i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var item = bytes.AsSpan(Header + i * ItemSize, ItemSize);
            string path = file.Path.Replace('/', '\\');
            if (path.Length >= MaxName) throw new PathTooLongException(file.Path);
            bool dated = file.Modified.Year > 1601;
            Put(item, 0, HasAttributes | ShowProgress | IsUnicode | (file.IsDirectory ? 0 : HasSize) | (dated ? HasModified : 0));
            Put(item, AttributesAt, file.IsDirectory ? Directory : Normal);
            if (dated) BinaryPrimitives.WriteInt64LittleEndian(item[ModifiedAt..], file.Modified.ToFileTimeUtc());
            Put(item, SizeHighAt, (uint)(file.Size >> 32));
            Put(item, SizeLowAt, (uint)file.Size);
            Encoding.Unicode.GetBytes(path, item[NameAt..]);
        }
        return bytes;

        static void Put(Span<byte> item, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(item[at..], value);
    }

    /// <summary>名字来自别的程序，已经去掉盘符、“..”和不能用的字符。</summary>
    public static List<OleFile> Read(ReadOnlySpan<byte> bytes)
    {
        List<OleFile> files = [];
        if (bytes.Length < Header) return files;
        int count = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(bytes), (bytes.Length - Header) / ItemSize);
        for (int i = 0; i < count; i++)
        {
            var item = bytes.Slice(Header + i * ItemSize, ItemSize);
            uint flags = Get(item, 0);
            string name = Encoding.Unicode.GetString(item.Slice(NameAt, MaxName * 2));
            int end = name.IndexOf('\0');
            if (end >= 0) name = name[..end];
            var parts = name.Split('\\', '/').Select(Clean).Where(p => p.Length > 0).ToArray();
            files.Add(new(parts.Length == 0 ? $"文件 {i + 1}" : string.Join('/', parts),
                (flags & HasAttributes) != 0 && (Get(item, AttributesAt) & Directory) != 0,
                (flags & HasSize) != 0 ? (long)Get(item, SizeHighAt) << 32 | Get(item, SizeLowAt) : 0, default));
        }
        return files;

        static uint Get(ReadOnlySpan<byte> item, int at) => BinaryPrimitives.ReadUInt32LittleEndian(item[at..]);
        static string Clean(string part) => string.Concat(part.Select(c => c < ' ' || "<>:\"|?*".Contains(c) ? '_' : c)).TrimEnd('.', ' ');
    }
}

[SupportedOSPlatform("windows")]
internal static unsafe class Ole
{
    public static readonly ushort FileList = Register("FileGroupDescriptorW"), FileContents = Register("FileContents"), PreferredEffect = Register("Preferred DropEffect");

    static ushort Register(string name) => (ushort)RegisterClipboardFormat(name);

    public static FormatEtc Format(ushort format, uint medium, int index = -1)
    {
        const uint Content = 1;
        return new() { Format = format, Aspect = Content, Index = index, Medium = medium };
    }

    /// <summary>对象的第几个方法。按 COM 的约定，前三个是 QueryInterface、AddRef、Release。</summary>
    public static nint Method(nint instance, int index) => (*(nint**)instance)[index];

    public static nint ToMemory(ReadOnlySpan<byte> bytes)
    {
        const uint Movable = 2;
        nint memory = GlobalAlloc(Movable, (nuint)Math.Max(bytes.Length, 1));
        if (memory == 0) throw new OutOfMemoryException();
        bytes.CopyTo(new Span<byte>(GlobalLock(memory), bytes.Length));
        GlobalUnlock(memory);
        return memory;
    }

    public static byte[] FromMemory(nint memory)
    {
        try { return new ReadOnlySpan<byte>(GlobalLock(memory), checked((int)GlobalSize(memory))).ToArray(); }
        finally { GlobalUnlock(memory); }
    }

    [DllImport("user32", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32", EntryPoint = "GetPropW", CharSet = CharSet.Unicode)] public static extern nint GetProperty(nint window, string name);
    [DllImport("kernel32")] static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32")] static extern void* GlobalLock(nint memory);
    [DllImport("kernel32")] static extern int GlobalUnlock(nint memory);
    [DllImport("kernel32")] static extern nuint GlobalSize(nint memory);
    [DllImport("ole32")] public static extern void ReleaseStgMedium(StorageMedium* medium);
    [DllImport("ole32")] public static extern int DoDragDrop(nint data, nint source, uint effects, uint* effect);
    [DllImport("ole32")] public static extern int RegisterDragDrop(nint window, nint target);
    [DllImport("ole32")] public static extern int RevokeDragDrop(nint window);
    [DllImport("shell32")] public static extern int SHCreateStdEnumFmtEtc(uint count, FormatEtc* formats, nint* enumerator);
}
