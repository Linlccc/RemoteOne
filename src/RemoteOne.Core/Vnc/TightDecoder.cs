using System.Runtime.InteropServices;

namespace RemoteOne.Core.Vnc;

/// <summary>
/// Tight 解码：文字和界面用调色板加 zlib，照片和视频用 JPEG。四条 zlib 流跨矩形连续使用，所以实例要跟着连接走。
/// </summary>
/// <param name="highColor">服务器发的是 16 位色。</param>
internal sealed class TightDecoder(bool highColor) : IDisposable
{
    const int MinCompressed = 12, MaxWidth = 2048;

    readonly ZlibSections?[] _streams = new ZlibSections?[4];
    readonly JpegDecoder _jpeg = new();
    readonly uint[] _palette = new uint[256];
    readonly byte[] _small = new byte[1024];
    byte[] _row = [];
    int[] _above = [];

    int PixelBytes => highColor ? 2 : 3;

    public void Dispose()
    {
        foreach (var stream in _streams) stream?.Dispose();
    }

    static RemoteSessionException Invalid() => new("服务器发来的 Tight 画面有错误");

    /// <summary>读一个矩形并画上去，返回用的是不是 JPEG。等待网络时不占用画面。</summary>
    public async ValueTask<bool> ReadAsync(Stream input, RemoteFramebuffer screen, PixelRegion r, CancellationToken ct)
    {
        int control = await ReadByteAsync(input, ct);
        for (int i = 0; i < 4; i++)
        {
            if ((control >> i & 1) == 0) continue;
            _streams[i]?.Dispose();
            _streams[i] = null;
        }
        switch (control >> 4)
        {
            case 8:
                await input.ReadExactlyAsync(_small.AsMemory(0, PixelBytes), ct);
                Fill(screen, r);
                return false;
            case 9:
                byte[] picture = await ReadSectionAsync(input, ct);
                lock (screen.Gate) _jpeg.Decode(picture, Target(screen, r), screen.Width, r.Width, r.Height);
                return true;
            case >= 8:
                throw Invalid();
        }
        if (r.Width > MaxWidth) throw Invalid();

        int filter = (control & 0x40) != 0 ? await ReadByteAsync(input, ct) : 0, colors = 0;
        if (filter > 2) throw Invalid();
        if (filter == 1)
        {
            colors = await ReadByteAsync(input, ct) + 1;
            if (colors < 2) throw Invalid();
            await input.ReadExactlyAsync(_small.AsMemory(0, colors * PixelBytes), ct);
            for (int i = 0; i < colors; i++) _palette[i] = ReadPixel(_small.AsSpan(i * PixelBytes));
        }
        int rowBytes = filter != 1 ? r.Width * PixelBytes : colors == 2 ? (r.Width + 7) / 8 : r.Width;
        long total = (long)rowBytes * r.Height;
        if (total == 0) return false;
        ZlibSections? stream = null;
        if (total < MinCompressed) await input.ReadExactlyAsync(_small.AsMemory(0, (int)total), ct); // 太短的不压缩
        else
        {
            byte[] section = await ReadSectionAsync(input, ct);
            stream = _streams[control >> 4 & 3] ??= new();
            stream.Feed(section);
        }
        Draw(screen, r, stream, filter, colors, rowBytes);
        return false;
    }

    async ValueTask<int> ReadByteAsync(Stream input, CancellationToken ct)
    {
        await input.ReadExactlyAsync(_small.AsMemory(0, 1), ct);
        return _small[0];
    }

    /// <summary>前面带 1 到 3 字节长度的一段。</summary>
    async ValueTask<byte[]> ReadSectionAsync(Stream input, CancellationToken ct)
    {
        int part = await ReadByteAsync(input, ct), length = part & 127;
        if ((part & 128) != 0)
        {
            part = await ReadByteAsync(input, ct);
            length |= (part & 127) << 7;
            if ((part & 128) != 0) length |= await ReadByteAsync(input, ct) << 14;
        }
        var data = new byte[length];
        await input.ReadExactlyAsync(data, ct);
        return data;
    }

    static Span<uint> Target(RemoteFramebuffer screen, PixelRegion r) =>
        MemoryMarshal.Cast<byte, uint>(screen.Pixels.AsSpan())[Math.Min(r.Y * screen.Width + r.X, screen.Width * screen.Height)..];

    uint ReadPixel(ReadOnlySpan<byte> data) => highColor ? ZrleDecoder.Expand((uint)(data[0] | data[1] << 8)) : (uint)(data[0] << 16 | data[1] << 8 | data[2]);

    void Fill(RemoteFramebuffer screen, PixelRegion r)
    {
        uint color = ReadPixel(_small);
        lock (screen.Gate)
        {
            var target = Target(screen, r);
            for (int y = 0; y < r.Height; y++) target.Slice(y * screen.Width, r.Width).Fill(color);
        }
    }

    void Draw(RemoteFramebuffer screen, PixelRegion r, ZlibSections? stream, int filter, int colors, int rowBytes)
    {
        if (_row.Length < rowBytes) _row = new byte[rowBytes];
        if (filter == 2)
        {
            int needed = (r.Width + 1) * 3;
            if (_above.Length < needed) _above = new int[needed];
            Array.Clear(_above);
        }
        lock (screen.Gate)
        {
            var pixels = Target(screen, r);
            for (int y = 0; y < r.Height; y++)
            {
                var row = _row.AsSpan(0, rowBytes);
                if (stream is null) _small.AsSpan(y * rowBytes, rowBytes).CopyTo(row);
                else
                    for (int done = 0; done < rowBytes;)
                    {
                        int read = stream.Read(row[done..]);
                        if (read == 0) throw Invalid();
                        done += read;
                    }
                var target = pixels.Slice(y * screen.Width, r.Width);
                if (filter == 2) Gradient(row, target);
                else if (filter == 0)
                    for (int x = 0; x < target.Length; x++) target[x] = ReadPixel(row[(x * PixelBytes)..]);
                else if (colors == 2)
                    for (int x = 0; x < target.Length; x++) target[x] = _palette[row[x >> 3] >> 7 - (x & 7) & 1];
                else
                    for (int x = 0; x < target.Length; x++) target[x] = row[x] < colors ? _palette[row[x]] : throw Invalid();
            }
        }
    }

    /// <summary>每个颜色分量发的是和预测值的差：左边加上边，减去左上角。</summary>
    void Gradient(ReadOnlySpan<byte> row, Span<uint> target)
    {
        Span<int> left = stackalloc int[3], corner = stackalloc int[3], value = stackalloc int[3];
        ReadOnlySpan<int> max = highColor ? [31, 63, 31] : [255, 255, 255];
        left.Clear();
        corner.Clear();
        for (int x = 0; x < target.Length; x++)
        {
            if (highColor)
            {
                int pixel = row[x * 2] | row[x * 2 + 1] << 8;
                (value[0], value[1], value[2]) = (pixel >> 11, pixel >> 5 & 63, pixel & 31);
            }
            else (value[0], value[1], value[2]) = (row[x * 3], row[x * 3 + 1], row[x * 3 + 2]);
            for (int c = 0; c < 3; c++)
            {
                int above = _above[x * 3 + c], predicted = Math.Clamp(left[c] + above - corner[c], 0, max[c]);
                corner[c] = above;
                _above[x * 3 + c] = left[c] = value[c] + predicted & max[c];
            }
            target[x] = highColor ? ZrleDecoder.Expand((uint)(left[0] << 11 | left[1] << 5 | left[2])) : (uint)(left[0] << 16 | left[1] << 8 | left[2]);
        }
    }
}
