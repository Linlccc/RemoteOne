using System.Buffers.Binary;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// 图形管线（MS-RDPEGFX）。GNOME 的远程桌面（Ubuntu、Fedora 等自带的那个）只用它传画面，而 IronRDP 的 .NET 接口没有提供，
/// 所以自己处理这个动态通道。只实现 GNOME 用到的部分；其他服务器走原来的方式，不会打开它。
/// </summary>
internal sealed class GraphicsPipeline(RemoteFramebuffer framebuffer)
{
    public const string ChannelName = "Microsoft::Windows::RDS::Graphics";

    const int Header = 8;
    const uint Version107 = 0x000A0701, NoH264 = 0x20;
    const ushort Progressive = 9;

    enum Command : ushort
    {
        SurfaceData = 1, ContextData = 2, DeleteContext = 3, SolidFill = 4, CopySurface = 5, CreateSurface = 9, DeleteSurface = 10,
        StartFrame = 11, EndFrame = 12, Acknowledge = 13, Reset = 14, MapToOutput = 15, Advertise = 18, Confirm = 19,
    }

    sealed class Surface(int width, int height)
    {
        public int Width => width;
        public int Height => height;
        public uint[] Pixels { get; } = new uint[width * height];
        public (int X, int Y)? Output { get; set; }

        public PixelRegion Clip(int left, int top, int right, int bottom)
        {
            (left, top) = (Math.Clamp(left, 0, width), Math.Clamp(top, 0, height));
            return new(left, top, Math.Clamp(right, 0, width) - left, Math.Clamp(bottom, 0, height) - top);
        }
    }

    readonly GraphicsBulk _bulk = new();
    readonly Dictionary<ushort, Surface> _surfaces = [];
    readonly List<(Surface Surface, PixelRegion Region)> _painted = [];
    uint _frames;

    /// <summary>服务器已经用它来传画面。</summary>
    public bool IsActive { get; private set; }

    /// <summary>通道打开后要先发的报文：说明版本，并且不要 H.264。</summary>
    public static byte[] Hello()
    {
        var message = new byte[Header + 14];
        WriteHeader(message, Command.Advertise);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(10), Version107);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(14), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(18), NoH264);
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
                    ProgressiveFrame.Draw(body.Take(body.Length32()), target.Pixels, target.Width, target.Height, region => _painted.Add((target, region)));
                    break;
                case Command.SurfaceData:
                    throw Unsupported();
                case Command.EndFrame:
                    changed |= Show();
                    replies.Add(Acknowledge(body.UInt32(), ++_frames));
                    break;
            }
            data = data[(int)length..];
        }
        return changed;
    }

    void Create(ushort id, int width, int height)
    {
        long total = _surfaces.Values.Sum(s => (long)s.Pixels.Length) + (long)width * height;
        if (width == 0 || height == 0 || total > 256 << 20) throw Invalid();
        _surfaces[id] = new(width, height);
    }

    Surface Find(ushort id) => _surfaces.TryGetValue(id, out var surface) ? surface : throw Invalid();

    void Fill(ref Reader body)
    {
        var surface = Find(body.UInt16());
        uint bgra = body.UInt32();
        uint pixel = 0xFF000000 | (bgra & 0xFF) << 16 | bgra & 0xFF00 | bgra >> 16 & 0xFF;
        for (int count = body.UInt16(); count > 0; count--)
        {
            var r = surface.Clip(body.UInt16(), body.UInt16(), body.UInt16(), body.UInt16());
            if (r.IsEmpty) continue;
            for (int y = r.Y; y < r.Y + r.Height; y++) surface.Pixels.AsSpan(y * surface.Width + r.X, r.Width).Fill(pixel);
            _painted.Add((surface, r));
        }
    }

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
                from.Pixels.AsSpan((source.Y + row) * from.Width + source.X, r.Width).CopyTo(to.Pixels.AsSpan((r.Y + row) * to.Width + r.X));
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
                    surface.Pixels.AsSpan(y * surface.Width + region.X, width).CopyTo(screen[((top + y) * framebuffer.Width + left + region.X)..]);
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
    internal static RemoteSessionException Unsupported() => new("服务器用了还不支持的画面编码");

    /// <summary>按顺序读取小端数值，不够时抛 <see cref="RemoteSessionException"/>。</summary>
    internal ref struct Reader(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> _data = data;

        public readonly bool IsEmpty => _data.IsEmpty;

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
