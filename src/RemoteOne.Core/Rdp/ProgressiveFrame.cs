namespace RemoteOne.Core.Rdp;

/// <summary>
/// RemoteFX 渐进编码的一帧（MS-RDPEGFX 2.2.4.2）。只支持一次传完整个图块的那种，GNOME 只用这种；
/// 先模糊后清晰的分步传输只有 Windows 会用，而连 Windows 时不走图形管线。
/// </summary>
internal static class ProgressiveFrame
{
    const ushort Region = 0xCCC4, SimpleTile = 0xCCC5, FirstTile = 0xCCC6, UpgradeTile = 0xCCC7;
    const int BlockHeader = 6;

    readonly record struct Tile(int X, int Y, int YQuant, int CbQuant, int CrQuant, int Start, int YLength, int CbLength, int CrLength);

    /// <summary>画到 <paramref name="surface"/> 上，每画好一块就报告它的范围。</summary>
    public static void Draw(ReadOnlySpan<byte> data, uint[] surface, int width, int height, Action<PixelRegion> painted)
    {
        while (!data.IsEmpty)
        {
            var header = new GraphicsPipeline.Reader(data);
            ushort type = header.UInt16();
            int length = header.Length32();
            if (length < BlockHeader || length > data.Length) throw GraphicsPipeline.Invalid();
            if (type == Region) DrawRegion(data[BlockHeader..length], surface, width, height, painted);
            data = data[length..];
        }
    }

    static void DrawRegion(ReadOnlySpan<byte> data, uint[] surface, int width, int height, Action<PixelRegion> painted)
    {
        var reader = new GraphicsPipeline.Reader(data);
        if (reader.Byte() != TileDecoder.Size) throw GraphicsPipeline.Invalid();
        int rectangles = reader.UInt16(), quants = reader.Byte(), progressiveQuants = reader.Byte();
        if ((reader.Byte() & 1) != 0) throw GraphicsPipeline.Unsupported(); // 另一种小波变换
        int tiles = reader.UInt16();
        int tileBytes = reader.Length32();

        var clips = new PixelRegion[rectangles];
        for (int i = 0; i < clips.Length; i++)
        {
            int x = Math.Min((int)reader.UInt16(), width), y = Math.Min((int)reader.UInt16(), height);
            clips[i] = new(x, y, Math.Min((int)reader.UInt16(), width - x), Math.Min((int)reader.UInt16(), height - y));
        }
        byte[] quant = reader.Take(quants * TileDecoder.QuantSize).ToArray();
        reader.Take(progressiveQuants * 16);
        byte[] bytes = reader.Take(tileBytes).ToArray();

        var list = new List<Tile>(Math.Min(tiles, bytes.Length / 22 + 1));
        for (int at = 0; at < bytes.Length;)
        {
            var tile = new GraphicsPipeline.Reader(bytes.AsSpan(at));
            ushort type = tile.UInt16();
            int length = tile.Length32();
            if (length < BlockHeader || length > bytes.Length - at) throw GraphicsPipeline.Invalid();
            if (type is FirstTile or UpgradeTile) throw GraphicsPipeline.Unsupported();
            if (type == SimpleTile)
            {
                int yQuant = tile.Byte(), cbQuant = tile.Byte(), crQuant = tile.Byte(), x = tile.UInt16(), y = tile.UInt16();
                if ((tile.Byte() & 1) != 0) throw GraphicsPipeline.Unsupported(); // 只传和上次的差别
                int yLength = tile.UInt16(), cbLength = tile.UInt16(), crLength = tile.UInt16();
                const int Fixed = 22;
                if (Fixed + yLength + cbLength + crLength > length || Math.Max(yQuant, Math.Max(cbQuant, crQuant)) >= quants) throw GraphicsPipeline.Invalid();
                if (x * TileDecoder.Size < width && y * TileDecoder.Size < height)
                    list.Add(new(x * TileDecoder.Size, y * TileDecoder.Size, yQuant, cbQuant, crQuant, at + Fixed, yLength, cbLength, crLength));
            }
            at += length;
        }

        // 每个图块互不相干，全屏刷新时有几百个，分给多个核心
        Parallel.ForEach(list, tile =>
        {
            Span<uint> pixels = stackalloc uint[TileDecoder.Size * TileDecoder.Size];
            ReadOnlySpan<byte> all = bytes, table = quant;
            TileDecoder.Decode(
                all.Slice(tile.Start, tile.YLength), all.Slice(tile.Start + tile.YLength, tile.CbLength),
                all.Slice(tile.Start + tile.YLength + tile.CbLength, tile.CrLength),
                table[(tile.YQuant * TileDecoder.QuantSize)..], table[(tile.CbQuant * TileDecoder.QuantSize)..], table[(tile.CrQuant * TileDecoder.QuantSize)..], pixels);
            foreach (var clip in clips) // 图块里只有这些范围内的内容有效
            {
                int left = Math.Max(tile.X, clip.X), right = Math.Min(tile.X + TileDecoder.Size, clip.X + clip.Width);
                int top = Math.Max(tile.Y, clip.Y), bottom = Math.Min(tile.Y + TileDecoder.Size, clip.Y + clip.Height);
                if (left >= right) continue;
                for (int y = top; y < bottom; y++)
                    pixels.Slice((y - tile.Y) * TileDecoder.Size + left - tile.X, right - left).CopyTo(surface.AsSpan(y * width + left));
            }
        });
        foreach (var clip in clips)
            if (!clip.IsEmpty) painted(clip);
    }
}
