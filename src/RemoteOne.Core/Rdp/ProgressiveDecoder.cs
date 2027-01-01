using System.Runtime.InteropServices;
using static RemoteOne.Core.Rdp.GraphicsPipeline;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// RemoteFX 渐进编码（MS-RDPEGFX 2.2.4.2），每个表面一个。画面分成 64×64 的图块，
/// Windows 先传模糊的，再分几次补清晰；GNOME 每次都传完整的。
/// </summary>
internal sealed class ProgressiveDecoder(uint[] surface, int width, int height)
{
    const ushort Region = 0xCCC4, SimpleTile = 0xCCC5, FirstTile = 0xCCC6, UpgradeTile = 0xCCC7;
    const int BlockHeader = 6, ProgressiveQuantSize = 1 + TileDecoder.QuantSize * 3;
    const byte FullQuality = 0xFF;

    /// <summary>图块在区域数据里的位置；<paramref name="Missing"/> 是这次传完后还差的细节在哪张表里，-1 表示不差。</summary>
    readonly record struct Part(ushort Type, int Start, int Length, int Missing);

    readonly int _columns = (width + TileDecoder.Size - 1) / TileDecoder.Size;
    readonly Dictionary<int, TileState> _tiles = [];
    readonly HashSet<int> _received = []; // 这一帧里收到过的图块，后面的区域可以再用

    /// <summary>画到表面上，每画好一块就报告它的范围。</summary>
    public void Draw(ReadOnlySpan<byte> data, Action<PixelRegion> painted)
    {
        while (!data.IsEmpty)
        {
            var header = new Reader(data);
            ushort type = header.UInt16();
            int length = header.Length32();
            if (length < BlockHeader || length > data.Length) throw Invalid();
            if (type == Region) DrawRegion(data[BlockHeader..length], painted);
            data = data[length..];
        }
    }

    public void EndFrame() => _received.Clear();

    void DrawRegion(ReadOnlySpan<byte> data, Action<PixelRegion> painted)
    {
        var reader = new Reader(data);
        if (reader.Byte() != TileDecoder.Size) throw Invalid();
        int rectangles = reader.UInt16(), quants = reader.Byte(), progressiveQuants = reader.Byte();
        bool extrapolated = (reader.Byte() & 1) != 0;
        reader.UInt16(); // 图块数，按长度读就够了
        int tileBytes = reader.Length32();

        var clips = new PixelRegion[rectangles];
        for (int i = 0; i < clips.Length; i++)
        {
            int x = Math.Min((int)reader.UInt16(), width), y = Math.Min((int)reader.UInt16(), height);
            clips[i] = new(x, y, Math.Min((int)reader.UInt16(), width - x), Math.Min((int)reader.UInt16(), height - y));
        }
        byte[] quant = reader.Take(quants * TileDecoder.QuantSize).ToArray(), progressive = reader.Take(progressiveQuants * ProgressiveQuantSize).ToArray();
        byte[] bytes = reader.Take(tileBytes).ToArray();

        var parts = new Dictionary<int, List<Part>>();
        for (int at = 0; at < bytes.Length;)
        {
            var header = new Reader(bytes.AsSpan(at));
            ushort type = header.UInt16();
            int length = header.Length32();
            if (length < BlockHeader || length > bytes.Length - at) throw Invalid();
            if (type is SimpleTile or FirstTile or UpgradeTile)
            {
                int yQuant = header.Byte(), cbQuant = header.Byte(), crQuant = header.Byte(), x = header.UInt16(), y = header.UInt16();
                if (type != UpgradeTile) header.Byte(); // 标志
                byte quality = type == SimpleTile ? FullQuality : header.Byte();
                int total = 0;
                for (int i = type == UpgradeTile ? 6 : 3; i > 0; i--) total += header.UInt16();
                if (type != UpgradeTile) header.UInt16(); // 图块后面附带的数据，没有用
                if (total > length - (bytes.Length - at - header.Remaining)) throw Invalid();
                if (Math.Max(yQuant, Math.Max(cbQuant, crQuant)) >= quants || quality != FullQuality && quality >= progressiveQuants) throw Invalid();
                if (x < _columns && y * TileDecoder.Size < height)
                {
                    ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(parts, y * _columns + x, out _);
                    (list ??= []).Add(new(type, at + BlockHeader, length - BlockHeader, quality == FullQuality ? -1 : quality * ProgressiveQuantSize + 1));
                }
            }
            at += length;
        }

        foreach (int index in parts.Keys)
        {
            _received.Add(index);
            if (!_tiles.ContainsKey(index)) _tiles[index] = new();
        }
        // 每个图块互不相干，全屏刷新时有几百个，分给多个核心
        Parallel.ForEach(_received, index =>
        {
            int left = index % _columns * TileDecoder.Size, top = index / _columns * TileDecoder.Size;
            var tile = _tiles[index];
            if (parts.TryGetValue(index, out var list))
                foreach (var part in list) Read(tile, part, bytes, quant, progressive, extrapolated);
            Show(tile, left, top, clips);
        });
        foreach (var clip in clips)
            if (!clip.IsEmpty) painted(clip);
    }

    static void Read(TileState tile, Part part, byte[] bytes, byte[] quant, byte[] progressive, bool extrapolated)
    {
        const int Size = TileDecoder.QuantSize;
        var reader = new Reader(bytes.AsSpan(part.Start, part.Length));
        var quants = reader.Take(3);
        reader.Take(4); // 位置
        Span<byte> missing = stackalloc byte[Size * 3];
        missing.Clear();
        if (part.Missing >= 0) progressive.AsSpan(part.Missing, Size * 3).CopyTo(missing);
        if (part.Type == UpgradeTile)
        {
            var lengths = new Reader(reader.Take(1 + 6 * 2)[1..]);
            for (int plane = 0; plane < 3; plane++)
            {
                var sparse = reader.Take(lengths.UInt16());
                TileDecoder.ReadUpgrade(tile, plane, sparse, reader.Take(lengths.UInt16()), missing.Slice(plane * Size, Size));
            }
        }
        else
        {
            bool difference = (reader.Byte() & 1) != 0;
            if (part.Type == FirstTile) reader.Byte(); // 清晰度，已经读过
            var lengths = new Reader(reader.Take(4 * 2));
            tile.Extrapolated = extrapolated;
            missing.CopyTo(tile.Missing);
            for (int plane = 0; plane < 3; plane++)
            {
                quant.AsSpan(quants[plane] * Size, Size).CopyTo(tile.Quant.AsSpan(plane * Size));
                TileDecoder.ReadFirst(tile, plane, reader.Take(lengths.UInt16()), difference);
            }
        }
    }

    /// <summary>图块里只有 <paramref name="clips"/> 范围内的内容有效。</summary>
    void Show(TileState tile, int left, int top, PixelRegion[] clips)
    {
        Span<uint> pixels = stackalloc uint[TileDecoder.Count];
        bool rendered = false;
        foreach (var clip in clips)
        {
            int x = Math.Max(left, clip.X), span = Math.Min(left + TileDecoder.Size, clip.X + clip.Width) - x;
            int y = Math.Max(top, clip.Y), bottom = Math.Min(top + TileDecoder.Size, clip.Y + clip.Height);
            if (span <= 0 || y >= bottom) continue;
            if (!rendered) TileDecoder.Render(tile, pixels);
            rendered = true;
            for (; y < bottom; y++) pixels.Slice((y - top) * TileDecoder.Size + x - left, span).CopyTo(surface.AsSpan(y * width + x));
        }
    }
}
