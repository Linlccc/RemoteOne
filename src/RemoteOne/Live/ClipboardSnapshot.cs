using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using AwAUI.Platform;

namespace RemoteOne;

/// <summary>交给剪贴板或拖放的本机文件，只需要位置，文件夹也一样。</summary>
internal sealed class LocalItem(string path) : StorageFile
{
    public override string Name => System.IO.Path.GetFileName(path);
    public override string Path => path;
    public override Task<Stream> OpenReadAsync() => Task.FromResult<Stream>(File.OpenRead(path));
    public override Task<Stream> OpenWriteAsync() => throw new NotSupportedException();
}

/// <summary>某一刻的系统剪贴板，借用完可以放回去。在界面线程上使用。</summary>
internal sealed class ClipboardSnapshot
{
    const int MaxBytes = 64 << 20;

    List<List<(string Type, byte[] Data)>>? _items; // macOS：原样保存每一种格式
    nint _version;
    string? _text;
    List<string> _files = [];

    /// <returns>剪贴板用不了，或内容没法完整保存时为 null。</returns>
    public static async Task<ClipboardSnapshot?> TakeAsync(Clipboard? clipboard)
    {
        if (OperatingSystem.IsMacOS()) return TakeMac();
        if (clipboard is null) return null;
        try
        {
            var snapshot = new ClipboardSnapshot { _files = [.. (await clipboard.GetFilesAsync()).Select(f => f.Path).OfType<string>()], _text = await clipboard.GetTextAsync() };
            // 图片和带格式的文字放不回原样，这时就不动剪贴板
            if (snapshot._files.Count == 0 && (await clipboard.GetHtmlAsync() is { Length: > 0 } || await clipboard.GetImageAsync() is not null)) return null;
            return snapshot;
        }
        catch (Exception) { return null; }
    }

    /// <summary>剪贴板还是 <paramref name="ours"/> 时才放回去；用户又复制了别的就不动。</summary>
    public async Task RestoreAsync(Clipboard clipboard, ClipboardSnapshot ours)
    {
        if (OperatingSystem.IsMacOS()) { RestoreMac(ours._version); return; }
        if (await TakeAsync(clipboard) is not { } now || !now._files.SequenceEqual(ours._files) || now._text != ours._text) return;
        if (_files.Count > 0) await clipboard.SetFilesAsync([.. _files.Select(f => new LocalItem(f))]);
        else if (_text is { Length: > 0 }) await clipboard.SetTextAsync(_text);
        else await clipboard.ClearAsync();
    }

    [SupportedOSPlatform("macos")]
    static nint Pasteboard => ObjC.Send(ObjC.Class("NSPasteboard"), "generalPasteboard");

    [SupportedOSPlatform("macos")]
    static ClipboardSnapshot? TakeMac()
    {
        nint pasteboard = Pasteboard, items = ObjC.Send(pasteboard, "pasteboardItems");
        List<List<(string, byte[])>> saved = [];
        long total = 0;
        for (nint i = 0, count = items == 0 ? 0 : ObjC.Send(items, "count"); i < count; i++)
        {
            nint item = ObjC.Send(items, "objectAtIndex:", i), types = ObjC.Send(item, "types");
            List<(string, byte[])> formats = [];
            for (nint t = 0, all = ObjC.Send(types, "count"); t < all; t++)
            {
                nint type = ObjC.Send(types, "objectAtIndex:", t), data = ObjC.Send(item, "dataForType:", type);
                if (data == 0 || ObjC.Text(type) is not { } name) continue;
                nint length = ObjC.Send(data, "length");
                if ((total += length) > MaxBytes) return null;
                var bytes = new byte[length];
                if (length > 0) Marshal.Copy(ObjC.Send(data, "bytes"), bytes, 0, bytes.Length);
                formats.Add((name, bytes));
            }
            saved.Add(formats);
        }
        return new() { _items = saved, _version = ObjC.Send(pasteboard, "changeCount") };
    }

    [SupportedOSPlatform("macos")]
    void RestoreMac(nint expected)
    {
        nint pasteboard = Pasteboard;
        if (_items is null || ObjC.Send(pasteboard, "changeCount") != expected) return;
        nint objects = ObjC.Send(ObjC.Class("NSMutableArray"), "array");
        foreach (var formats in _items)
        {
            nint item = ObjC.Send(ObjC.Send(ObjC.Class("NSPasteboardItem"), "alloc"), "init");
            foreach (var (type, bytes) in formats)
            {
                nint buffer = Marshal.AllocHGlobal(Math.Max(bytes.Length, 1));
                Marshal.Copy(bytes, 0, buffer, bytes.Length);
                ObjC.Send(item, "setData:forType:", ObjC.Send(ObjC.Class("NSData"), "dataWithBytes:length:", buffer, bytes.Length), ObjC.String(type));
                Marshal.FreeHGlobal(buffer);
            }
            ObjC.Send(objects, "addObject:", item);
            ObjC.Send(item, "release");
        }
        ObjC.Send(pasteboard, "clearContents");
        if (_items.Count > 0) ObjC.Send(pasteboard, "writeObjects:", objects);
    }
}
