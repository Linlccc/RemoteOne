using System.Buffers.Binary;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// 图形管线（MS-RDPEGFX）。Windows 用它传画面比原来的方式省很多流量，GNOME 的远程桌面（Ubuntu、Fedora 等自带的那个）只用它；
/// 而 IronRDP 的 .NET 接口没有提供，所以自己处理这个动态通道。不支持它的服务器（如 xrdp 的旧版本）不会打开它。
/// </summary>
internal sealed class GraphicsPipeline(RemoteFramebuffer framebuffer)
{
    public const string ChannelName = "Microsoft::Windows::RDS::Graphics";

    const int Header = 8;
    const uint NoH264 = 0x20, NoScaling = 0x80;
    const ushort Progressive = 9;
    const long MaxPixels = 64 << 20; // 表面加缓存，约 256 MB

    /// <summary>声明支持的版本和选项。旧的 Windows 只认识前两个，它们默认就没有 H.264。</summary>
    static readonly (uint Version, uint Flags)[] Versions =
        [(0x00080004, 0), (0x00080105, 0), (0x000A0002, NoH264), (0x000A0701, NoH264 | NoScaling)];

    enum Command : ushort
    {
        SurfaceData = 1, ContextData = 2, DeleteContext = 3, SolidFill = 4, CopySurface = 5,
        SurfaceToCache = 6, CacheToSurface = 7, EvictCache = 8, CreateSurface = 9, DeleteSurface = 10, StartFrame = 11, EndFrame = 12, Acknowledge = 13, Reset = 14, MapToOutput = 15, Advertise = 18, Confirm = 19,
    }

    /// <summary><see cref="Command.SurfaceData"/> 里的画面编码。</summary>
    enum Codec : ushort { None = 0, Clear = 8, Planar = 10, Alpha = 12 }

    sealed class Surface(int width, int height)
    {
        ProgressiveDecoder? _progressive;

        public int Width => width;
        public int Height => height;
        public uint[] Pixels { get; } = new uint[width * height];
        public (int X, int Y)? Output { get; set; }

        public ProgressiveDecoder Progressive => _progressive ??= new(Pixels, width, height);
        public void EndFrame() => _progressive?.EndFrame();

        public Span<uint> Row(int x, int y, int length) => Pixels.AsSpan(y * width + x, length);

        public PixelRegion Clip(int left, int top, int right, int bottom)
        {
            (left, top) = (Math.Clamp(left, 0, width), Math.Clamp(top, 0, height));
            return new(left, top, Math.Clamp(right, 0, width) - left, Math.Clamp(bottom, 0, height) - top);
        }
    }

    readonly GraphicsBulk _bulk = new();
    readonly Dictionary<ushort, Surface> _surfaces = [];
    readonly Dictionary<ushort, (uint[] Pixels, int Width)> _cache = [];
    readonly ClearCodec _clearCodec = new();
    readonly List<(Surface Surface, PixelRegion Region)> _painted = [];
    uint[] _bitmap = [];
    uint _frames;

    /// <summary>服务器已经用它来传画面。</summary>
    public bool IsActive { get; private set; }

    /// <summary>通道打开后要先发的报文：说明版本，并且不要 H.264。</summary>
    public static byte[] Hello()
    {
        const int Entry = 12;
        var message = new byte[Header + 2 + Versions.Length * Entry];
        WriteHeader(message, Command.Advertise);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(Header), (ushort)Versions.Length);
        for (int i = 0; i < Versions.Length; i++)
        {
            var entry = message.AsSpan(Header + 2 + i * Entry);
            BinaryPrimitives.WriteUInt32LittleEndian(entry, Versions[i].Version);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], 4); // 选项的长度
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], Versions[i].Flags);
        }
        return message;
    }

    /// <summary>处理通道上收到的一条消息。返回画面有没有变化；要回复的报文放进 <paramref name="replies"/>。</summary>
    public bool Process(ReadOnlySpan<byte> message, List<byte[]> replies)
    {
        bool changed = false;
        var data = _bulk.Decompress(message);
        while (!data.IsEmpty)
        {
            if (data.Length < Header || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) is var length && (length < Header || length > data.Length)) throw Invalid();
            var command = (Command)BinaryPrimitives.ReadUInt16LittleEndian(data);
            var body = new Reader(data[Header..(int)length]);
            switch (command)
            {
                case Command.Reset:
                    framebuffer.Resize(body.Dimension(), body.Dimension());
                    IsActive = changed = true;
                    break;
                case Command.CreateSurface:
                    Create(body.UInt16(), body.UInt16(), body.UInt16());
                    break;
                case Command.DeleteSurface:
                    _surfaces.Remove(body.UInt16());
                    break;
                case Command.MapToOutput:
                    var mapped = Find(body.UInt16());
                    body.Take(2);
                    mapped.Output = (body.Dimension(), body.Dimension());
                    _painted.Add((mapped, new(0, 0, mapped.Width, mapped.Height)));
                    break;
                case Command.SolidFill:
                    Fill(ref body);
                    break;
                case Command.CopySurface:
                    Copy(ref body);
                    break;
                case Command.ContextData:
                    var target = Find(body.UInt16());
                    if (body.UInt16() != Progressive) throw Unsupported();
                    body.Take(5); // 编码上下文和像素格式
                    target.Progressive.Draw(body.Take(body.Length32()), region => _painted.Add((target, region)));
                    break;
                case Command.SurfaceData:
                    DrawBitmap(ref body);
                    break;
                case Command.SurfaceToCache:
                    Store(ref body);
                    break;
                case Command.CacheToSurface:
                    Paste(ref body);
                    break;
                case Command.EvictCache:
                    _cache.Remove(body.UInt16());
                    break;
                case Command.EndFrame:
                    changed |= Show();
                    foreach (var surface in _surfaces.Values) surface.EndFrame();
                    replies.Add(Acknowledge(body.UInt32(), ++_frames));
                    break;
            }
            data = data[(int)length..];
        }
        return changed;
    }

    void Create(ushort id, int width, int height)
    {
        if (width == 0 || height == 0) throw Invalid();
        _surfaces.Remove(id);
        Reserve((long)width * height);
        _surfaces[id] = new(width, height);
    }

    /// <summary>服务器能让我们占用的内存有上限。</summary>
    void Reserve(long pixels)
    {
        if (_surfaces.Values.Sum(s => (long)s.Pixels.Length) + _cache.Values.Sum(c => (long)c.Pixels.Length) + pixels > MaxPixels) throw Invalid();
    }

    Surface Find(ushort id) => _surfaces.TryGetValue(id, out var surface) ? surface : throw Invalid();

    void Fill(ref Reader body)
    {
        var surface = Find(body.UInt16());
        uint pixel = FromBgr(body.UInt32());
        for (int count = body.UInt16(); count > 0; count--)
        {
            var r = surface.Clip(body.UInt16(), body.UInt16(), body.UInt16(), body.UInt16());
            if (r.IsEmpty) continue;
            for (int y = r.Y; y < r.Y + r.Height; y++) surface.Row(r.X, y, r.Width).Fill(pixel);
            _painted.Add((surface, r));
        }
    }

    void DrawBitmap(ref Reader body)
    {
        var surface = Find(body.UInt16());
        var codec = (Codec)body.UInt16();
        body.Take(1); // 像素格式，只有带不带透明度的区别
        int left = body.UInt16(), top = body.UInt16(), width = body.UInt16() - left, height = body.UInt16() - top;
        var data = body.Take(body.Length32());
        if (codec == Codec.Alpha) return; // 只有单独显示应用窗口时才需要透明度
        if (width <= 0 || height <= 0 || left + width > surface.Width || top + height > surface.Height) throw Invalid();

        if (_bitmap.Length < width * height) _bitmap = new uint[width * height];
        var bitmap = _bitmap.AsSpan(0, width * height);
        switch (codec)
        {
            case Codec.None:
                if (data.Length < bitmap.Length * 4) throw Invalid();
                var bgra = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(data[..(bitmap.Length * 4)]);
                for (int i = 0; i < bitmap.Length; i++) bitmap[i] = FromBgr(bgra[i]);
                break;
            case Codec.Clear:
                for (int y = 0; y < height; y++) surface.Row(left, top + y, width).CopyTo(bitmap[(y * width)..]);
                _clearCodec.Decode(data, bitmap, width);
                break;
            case Codec.Planar:
                PlanarCodec.Decode(data, bitmap, width);
                break;
            default:
                throw Unsupported();
        }
        for (int y = 0; y < height; y++) bitmap.Slice(y * width, width).CopyTo(surface.Row(left, top + y, width));
        _painted.Add((surface, new(left, top, width, height)));
    }

    /// <summary>把表面上的一块存起来，以后再出现时不用重新传。</summary>
    void Store(ref Reader body)
    {
        var surface = Find(body.UInt16());
        body.Take(8); // 内容的标识，只在断开后还留着缓存时才有用
        ushort slot = body.UInt16();
        var r = surface.Clip(body.UInt16(), body.UInt16(), body.UInt16(), body.UInt16());
        if (r.IsEmpty) return;
        _cache.Remove(slot);
        Reserve((long)r.Width * r.Height);
        var pixels = new uint[r.Width * r.Height];
        for (int y = 0; y < r.Height; y++) surface.Row(r.X, r.Y + y, r.Width).CopyTo(pixels.AsSpan(y * r.Width));
        _cache[slot] = (pixels, r.Width);
    }

    void Paste(ref Reader body)
    {
        ushort slot = body.UInt16();
        var surface = Find(body.UInt16());
        if (!_cache.TryGetValue(slot, out var item)) return;
        for (int count = body.UInt16(); count > 0; count--)
        {
            int x = body.UInt16(), y = body.UInt16();
            var r = surface.Clip(x, y, x + item.Width, y + item.Pixels.Length / item.Width);
            if (r.IsEmpty) continue;
            for (int i = 0; i < r.Height; i++) item.Pixels.AsSpan(i * item.Width, r.Width).CopyTo(surface.Row(r.X, r.Y + i, r.Width));
            _painted.Add((surface, r));
        }
    }

    static uint FromBgr(uint bgra) => 0xFF000000 | (bgra & 0xFF) << 16 | bgra & 0xFF00 | bgra >> 16 & 0xFF;

    void Copy(ref Reader body)
    {
        Surface from = Find(body.UInt16()), to = Find(body.UInt16());
        var source = from.Clip(body.UInt16(), body.UInt16(), body.UInt16(), body.UInt16());
        for (int count = body.UInt16(); count > 0; count--)
        {
            int x = body.UInt16(), y = body.UInt16();
            var r = to.Clip(x, y, x + source.Width, y + source.Height);
            if (r.IsEmpty) continue;
            for (int i = 0; i < r.Height; i++)
            {
                int row = from == to && y > source.Y ? r.Height - 1 - i : i; // 同一个表面里往下移时从最后一行开始，免得盖掉还没复制的
                from.Row(source.X, source.Y + row, r.Width).CopyTo(to.Row(r.X, r.Y + row, r.Width));
            }
            _painted.Add((to, r));
        }
    }

    /// <summary>一帧画完后一起放到画面上，不会看到画了一半的样子。</summary>
    bool Show()
    {
        bool changed = false;
        lock (framebuffer.Gate)
        {
            var screen = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(framebuffer.Pixels.AsSpan());
            foreach (var (surface, region) in _painted)
            {
                if (surface.Output is not var (left, top)) continue;
                int width = Math.Min(region.Width, framebuffer.Width - left - region.X), height = Math.Min(region.Height, framebuffer.Height - top - region.Y);
                if (width <= 0 || height <= 0) continue;
                for (int y = region.Y; y < region.Y + height; y++)
                    surface.Row(region.X, y, width).CopyTo(screen[((top + y) * framebuffer.Width + left + region.X)..]);
                framebuffer.MarkDirty(new(left + region.X, top + region.Y, width, height));
                changed = true;
            }
        }
        _painted.Clear();
        return changed;
    }

    static byte[] Acknowledge(uint frame, uint total)
    {
        var message = new byte[Header + 12];
        WriteHeader(message, Command.Acknowledge);
        // 第一项是还没处理的数量，0 表示不提供
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(12), frame);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(16), total);
        return message;
    }

    static void WriteHeader(byte[] message, Command command)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(message, (ushort)command);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), (uint)message.Length);
    }

    internal static RemoteSessionException Invalid() => new("服务器发来的画面数据有错误");
    internal static RemoteSessionException Unsupported() => new("服务器用了还不支持的画面编码") { IsUnsupportedGraphics = true };

    /// <summary>按顺序读取小端数值，不够时抛 <see cref="RemoteSessionException"/>。</summary>
    internal ref struct Reader(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> _data = data;

        public readonly bool IsEmpty => _data.IsEmpty;
        public readonly int Remaining => _data.Length;
        public readonly byte Peek() => _data[0];

        public ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > _data.Length) throw Invalid();
            var taken = _data[..count];
            _data = _data[count..];
            return taken;
        }

        public byte Byte() => Take(1)[0];
        public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public int Length32() => UInt32() is <= int.MaxValue and var value ? (int)value : throw Invalid();
        public int Dimension() => UInt32() is <= RemoteFramebuffer.MaxDimension and var value ? (int)value : throw Invalid();
    }
}
