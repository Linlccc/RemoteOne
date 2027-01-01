using static RemoteOne.Core.Rdp.GraphicsPipeline;

namespace RemoteOne.Core.Rdp;

/// <summary>平面编码（MS-RDPEGDI 2.2.2.5.1）：红、绿、蓝各存一个平面，每行可以只存和上一行的差别。</summary>
internal static class PlanarCodec
{
    public static void Decode(ReadOnlySpan<byte> data, Span<uint> pixels, int width)
    {
        const byte ColorLoss = 0x07, Compressed = 0x10, NoAlpha = 0x20;
        var reader = new Reader(data);
        byte header = reader.Byte();
        if ((header & ColorLoss) != 0) throw Unsupported(); // 换算成亮度和色度的那种，图形管线里不用
        pixels.Fill(0xFF000000);
        var plane = new byte[pixels.Length];
        for (int shift = (header & NoAlpha) != 0 ? 0 : -8; shift <= 16; shift += 8)
        {
            if ((header & Compressed) != 0) Expand(ref reader, plane, width);
            else reader.Take(plane.Length).CopyTo(plane);
            if (shift < 0) continue; // 透明度
            for (int i = 0; i < plane.Length; i++) pixels[i] |= (uint)plane[i] << shift;
        }
    }

    static void Expand(ref Reader reader, Span<byte> plane, int width)
    {
        for (int top = 0; top < plane.Length; top += width)
        {
            var row = plane.Slice(top, width);
            byte last = 0;
            for (int x = 0; x < width;)
            {
                byte control = reader.Byte();
                int raw = control >> 4, run = control & 15;
                if (control == 0) throw Invalid();
                if (run is 1 or 2) (run, raw) = (run * 16 + raw, 0);
                if (raw + run > width - x) throw Invalid();
                reader.Take(raw).CopyTo(row[x..]);
                x += raw;
                if (raw > 0) last = row[x - 1];
                row.Slice(x, run).Fill(last);
                x += run;
            }
            if (top == 0) continue;
            var above = plane.Slice(top - width, width);
            for (int x = 0; x < width; x++) row[x] = (byte)(above[x] + (row[x] >> 1 ^ -(row[x] & 1))); // 最低位是符号
        }
    }
}
