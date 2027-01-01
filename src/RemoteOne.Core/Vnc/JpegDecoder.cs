using System.Buffers.Binary;
using System.Runtime.Intrinsics;

namespace RemoteOne.Core.Vnc;

/// <summary>
/// VNC 的 Tight 编码里的 JPEG（T.81 的基线方式，8 位，灰度或三个分量）。VNC 服务器只用这一种，遇到其他的当作数据有误。
/// 实例可以反复使用，缓冲会留着。
/// </summary>
internal sealed class JpegDecoder
{
    const int Size = Dct.Size, Count = Dct.Count, FastBits = 9;

    sealed class Component
    {
        public byte Id;
        public int Horizontal, Vertical, Quant, Dc, Ac, Previous;
        /// <summary>解出来的采样值，每行 <see cref="Stride"/> 个。</summary>
        public byte[] Samples = [];
        public int Stride;
    }

    /// <summary>短的编码查表一步得到；长的按长度逐级比较。</summary>
    sealed class HuffmanTable
    {
        public readonly ushort[] Fast = new ushort[1 << FastBits]; // 高 8 位是长度，低 8 位是值；0 表示要走慢的
        public readonly int[] Limit = new int[18], Offset = new int[17];
        public byte[] Values = [];

        public void Build(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> values)
        {
            Values = values.ToArray();
            Array.Clear(Fast);
            int code = 0, index = 0;
            for (int length = 1; length <= 16; length++)
            {
                Offset[length] = index - code;
                for (int i = 0; i < counts[length - 1]; i++, code++, index++)
                {
                    if (code >= 1 << length) throw Invalid();
                    if (length > FastBits) continue;
                    Fast.AsSpan(code << FastBits - length, 1 << FastBits - length).Fill((ushort)(length << 8 | Values[index]));
                }
                Limit[length] = code << 16 - length;
                code <<= 1;
            }
            Limit[17] = int.MaxValue;
        }
    }

    /// <summary>压缩数据里的比特，从高位读起。数据不够时补 0，由调用方最后检查。</summary>
    ref struct BitReader(ReadOnlySpan<byte> data)
    {
        readonly ReadOnlySpan<byte> _data = data;
        int _position, _available;
        ulong _bits;

        /// <summary>读过了头：数据被截断。</summary>
        public int Missing { get; private set; }

        void Fill()
        {
            while (_available <= 56)
            {
                int value = 0;
                if (_position < _data.Length)
                {
                    value = _data[_position];
                    // FF 后面跟 00 表示数据里的 FF，跟别的是标记，这一段到此为止
                    if (value != 0xFF) _position++;
                    else if (_position + 1 < _data.Length && _data[_position + 1] == 0) _position += 2;
                    else { value = 0; Missing++; }
                }
                else Missing++;
                _bits |= (ulong)value << 56 - _available;
                _available += 8;
            }
        }

        public int Decode(HuffmanTable table)
        {
            if (_available < 16) Fill();
            int peek = (int)(_bits >> 48), fast = table.Fast[peek >> 16 - FastBits];
            if (fast != 0)
            {
                Skip(fast >> 8);
                return fast & 255;
            }
            int length = 1;
            while (peek >= table.Limit[length]) length++;
            if (length > 16) throw Invalid();
            int index = (peek >> 16 - length) + table.Offset[length];
            if ((uint)index >= (uint)table.Values.Length) throw Invalid();
            Skip(length);
            return table.Values[index];
        }

        /// <summary>读一个带符号的数（T.81 的 RECEIVE 和 EXTEND）。</summary>
        public int Receive(int length)
        {
            if (length == 0) return 0;
            if (_available < length) Fill();
            int value = (int)(_bits >> 64 - length);
            Skip(length);
            return value < 1 << length - 1 ? value - (1 << length) + 1 : value;
        }

        void Skip(int count)
        {
            _bits <<= count;
            _available -= count;
        }

        /// <summary>到下一个重新开始的标记，返回是否找到。</summary>
        public bool Restart()
        {
            (_bits, _available, Missing) = (0, 0, 0);
            while (_position + 1 < _data.Length)
            {
                if (_data[_position] == 0xFF && _data[_position + 1] is >= 0xD0 and <= 0xD7)
                {
                    _position += 2;
                    return true;
                }
                _position++;
            }
            return false;
        }
    }

    readonly ushort[][] _quants = [.. Enumerable.Range(0, 4).Select(_ => new ushort[Count])];
    readonly HuffmanTable[] _dc = [new(), new(), new(), new()], _ac = [new(), new(), new(), new()];
    readonly Component[] _all = [new(), new(), new()];
    readonly int[][] _rows = [[], [], []];

    static RemoteSessionException Invalid() => new("服务器发来的 JPEG 画面有错误");

    /// <summary>解码并写到画面上（BGRX）。图片的尺寸必须和 <paramref name="width"/>、<paramref name="height"/> 一样。</summary>
    public void Decode(ReadOnlySpan<byte> data, Span<uint> pixels, int stride, int width, int height)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) throw Invalid();
        int at = 2, restart = 0, components = 0;
        bool isRgb = false;
        while (true)
        {
            while (at < data.Length && data[at] != 0xFF) at++;
            while (at < data.Length && data[at] == 0xFF) at++;
            if (at + 3 > data.Length) throw Invalid();
            byte marker = data[at++];
            if (marker is 0 or 1 or >= 0xD0 and <= 0xD7) continue;
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[at..]);
            if (length < 2 || at + length > data.Length) throw Invalid();
            var body = data.Slice(at + 2, length - 2);
            at += length;
            switch (marker)
            {
                case 0xC0 or 0xC1:
                    components = ReadFrame(body, width, height);
                    break;
                case 0xC4:
                    ReadHuffmanTables(body);
                    break;
                case 0xDB:
                    ReadQuants(body);
                    break;
                case 0xDD:
                    if (body.Length < 2) throw Invalid();
                    restart = BinaryPrimitives.ReadUInt16BigEndian(body);
                    break;
                case 0xEE: // Adobe 的说明：三个分量直接是红绿蓝
                    isRgb = body.Length >= 12 && body.StartsWith("Adobe"u8) && body[11] == 0;
                    break;
                case 0xDA:
                    if (components == 0) throw Invalid();
                    ReadScanHeader(body, components);
                    ReadScan(data[at..], width, height, components, restart);
                    Show(pixels, stride, width, height, components, isRgb);
                    return;
                case 0xC2 or 0xC3 or (>= 0xC5 and <= 0xCF and not 0xC8 and not 0xCC) or 0xD9:
                    throw Invalid();
            }
        }
    }

    int ReadFrame(ReadOnlySpan<byte> body, int width, int height)
    {
        if (body.Length < 6 || body[0] != 8 || BinaryPrimitives.ReadUInt16BigEndian(body[1..]) != height || BinaryPrimitives.ReadUInt16BigEndian(body[3..]) != width) throw Invalid();
        int count = body[5];
        if (count is not (1 or 3) || body.Length < 6 + count * 3) throw Invalid();
        for (int i = 0; i < count; i++)
        {
            var c = _all[i];
            (c.Id, c.Horizontal, c.Vertical, c.Quant) = (body[6 + i * 3], body[7 + i * 3] >> 4, body[7 + i * 3] & 15, body[8 + i * 3]);
            if (c.Horizontal is not (1 or 2 or 4) || c.Vertical is not (1 or 2 or 4) || c.Quant > 3) throw Invalid();
        }
        if (count == 1) (_all[0].Horizontal, _all[0].Vertical) = (1, 1); // 只有一个分量时不交错，采样比例没有意义
        return count;
    }

    void ReadQuants(ReadOnlySpan<byte> body)
    {
        while (!body.IsEmpty)
        {
            int id = body[0] & 15, bytes = (body[0] >> 4) + 1;
            if (id > 3 || bytes > 2 || body.Length < 1 + Count * bytes) throw Invalid();
            for (int i = 0; i < Count; i++)
                _quants[id][i] = bytes == 1 ? body[1 + i] : BinaryPrimitives.ReadUInt16BigEndian(body[(1 + i * 2)..]);
            body = body[(1 + Count * bytes)..];
        }
    }

    void ReadHuffmanTables(ReadOnlySpan<byte> body)
    {
        while (!body.IsEmpty)
        {
            if (body.Length < 17 || (body[0] & 15) > 3 || body[0] >> 4 > 1) throw Invalid();
            var counts = body.Slice(1, 16);
            int total = 0;
            foreach (byte n in counts) total += n;
            if (total > 256 || body.Length < 17 + total) throw Invalid();
            (body[0] >> 4 == 0 ? _dc : _ac)[body[0] & 15].Build(counts, body.Slice(17, total));
            body = body[(17 + total)..];
        }
    }

    void ReadScanHeader(ReadOnlySpan<byte> body, int components)
    {
        if (body.Length < 1 + components * 2 || body[0] != components) throw Invalid();
        for (int i = 0; i < components; i++)
        {
            var c = _all[i];
            if (body[1 + i * 2] != c.Id) throw Invalid();
            (c.Dc, c.Ac) = (body[2 + i * 2] >> 4, body[2 + i * 2] & 15);
            if (c.Dc > 3 || c.Ac > 3) throw Invalid();
        }
    }

    int _maxHorizontal, _maxVertical;

    void ReadScan(ReadOnlySpan<byte> data, int width, int height, int components, int restart)
    {
        (_maxHorizontal, _maxVertical) = (1, 1);
        for (int i = 0; i < components; i++)
            (_maxHorizontal, _maxVertical) = (Math.Max(_maxHorizontal, _all[i].Horizontal), Math.Max(_maxVertical, _all[i].Vertical));
        int columns = (width + _maxHorizontal * Size - 1) / (_maxHorizontal * Size), rows = (height + _maxVertical * Size - 1) / (_maxVertical * Size);
        for (int i = 0; i < components; i++)
        {
            var c = _all[i];
            c.Stride = columns * c.Horizontal * Size;
            int needed = c.Stride * rows * c.Vertical * Size;
            if (c.Samples.Length < needed) c.Samples = new byte[needed];
            c.Previous = 0;
        }

        var bits = new BitReader(data);
        Span<float> input = stackalloc float[Count], output = stackalloc float[Count];
        int left = restart;
        for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++)
            {
                if (restart > 0 && left-- == 0)
                {
                    if (!bits.Restart()) throw Invalid();
                    for (int i = 0; i < components; i++) _all[i].Previous = 0;
                    left = restart - 1;
                }
                for (int i = 0; i < components; i++)
                {
                    var c = _all[i];
                    for (int v = 0; v < c.Vertical; v++)
                        for (int h = 0; h < c.Horizontal; h++)
                            ReadBlock(ref bits, c, input, output, ((row * c.Vertical + v) * c.Stride + column * c.Horizontal + h) * Size);
                }
                if (bits.Missing > 64) throw Invalid(); // 正常结尾最多多读几个字节
            }
    }

    void ReadBlock(ref BitReader bits, Component c, scoped Span<float> input, scoped Span<float> output, int at)
    {
        var quant = _quants[c.Quant];
        int size = bits.Decode(_dc[c.Dc]);
        if (size > 11) throw Invalid();
        c.Previous += bits.Receive(size);
        float dc = c.Previous * quant[0];
        int rows = 1, columns = 1;
        bool varied = false;
        var table = _ac[c.Ac];
        for (int i = 1; i < Count; i++)
        {
            int code = bits.Decode(table), length = code & 15;
            i += code >> 4;
            if (length == 0)
            {
                if (code == 0xF0) continue;
                break;
            }
            if (i >= Count) throw Invalid();
            if (!varied) input.Clear();
            varied = true;
            int place = Dct.Zigzag[i];
            input[place] = bits.Receive(length) * quant[i];
            rows |= 1 << place / Size;
            columns |= 1 << place % Size;
        }

        var samples = c.Samples.AsSpan(at);
        if (!varied)
        {
            byte flat = (byte)Math.Clamp((int)MathF.Floor(dc / Size + 128.5f), 0, 255);
            for (int y = 0; y < Size; y++) samples.Slice(y * c.Stride, Size).Fill(flat);
            return;
        }
        input[0] = dc;
        Dct.Inverse(input, rows, columns, output);
        for (int y = 0; y < Size; y++)
        {
            var line = Vector256.ConvertToInt32(Vector256.Floor(Vector256.Create(output.Slice(y * Size, Size)) + Vector256.Create(128.5f)));
            line = Vector256.Min(Vector256.Max(line, Vector256<int>.Zero), Vector256.Create(255));
            var narrow = Vector128.Narrow(line.GetLower(), line.GetUpper()).AsUInt16();
            Vector64.Narrow(narrow.GetLower(), narrow.GetUpper()).CopyTo(samples[(y * c.Stride)..]);
        }
    }

    // ---------------------------------------------------------------- 颜色

    void Show(Span<uint> pixels, int stride, int width, int height, int components, bool isRgb)
    {
        for (int i = 0; i < components; i++)
            if (_rows[i].Length < width + Size) _rows[i] = new int[width + Size];
        for (int y = 0; y < height; y++)
        {
            var target = pixels.Slice(y * stride, width);
            for (int i = 0; i < components; i++) Widen(_all[i], y, _rows[i], width);
            if (components == 1)
                for (int x = 0; x < width; x++) target[x] = (uint)_rows[0][x] * 0x010101;
            else if (isRgb)
                for (int x = 0; x < width; x++) target[x] = (uint)(_rows[0][x] << 16 | _rows[1][x] << 8 | _rows[2][x]);
            else Convert(_rows[0], _rows[1], _rows[2], target);
        }
    }

    /// <summary>取出一行；颜色分量比亮度少时，每个值用几次。</summary>
    void Widen(Component c, int y, int[] row, int width)
    {
        var source = c.Samples.AsSpan(y * c.Vertical / _maxVertical * c.Stride, c.Stride);
        switch (_maxHorizontal / c.Horizontal)
        {
            case 1:
                for (int x = 0; x < width; x++) row[x] = source[x];
                break;
            case 2:
                for (int x = 0; x < width; x += 2) row[x] = row[x + 1] = source[x / 2];
                break;
            default:
                for (int x = 0; x < width; x++) row[x] = source[x * c.Horizontal / _maxHorizontal];
                break;
        }
    }

    /// <summary>YCbCr 换成红绿蓝（JFIF），系数放大 65536 倍。</summary>
    static void Convert(int[] luma, int[] blue, int[] red, Span<uint> target)
    {
        int x = 0;
        for (; x <= target.Length - Vector256<int>.Count; x += Vector256<int>.Count)
        {
            var y = (Vector256.Create(luma, x) << 16) + Vector256.Create(1 << 15);
            Vector256<int> cb = Vector256.Create(blue, x) - Vector256.Create(128), cr = Vector256.Create(red, x) - Vector256.Create(128);
            var r = Clamp(y + cr * 91881 >> 16);
            var g = Clamp(y - cb * 22554 - cr * 46802 >> 16);
            var b = Clamp(y + cb * 116130 >> 16);
            (r << 16 | g << 8 | b).AsUInt32().CopyTo(target[x..]);
        }
        for (; x < target.Length; x++)
        {
            int y = (luma[x] << 16) + (1 << 15), cb = blue[x] - 128, cr = red[x] - 128;
            target[x] = (uint)(Math.Clamp(y + cr * 91881 >> 16, 0, 255) << 16
                | Math.Clamp(y - cb * 22554 - cr * 46802 >> 16, 0, 255) << 8 | Math.Clamp(y + cb * 116130 >> 16, 0, 255));
        }

        static Vector256<int> Clamp(Vector256<int> value) => Vector256.Min(Vector256.Max(value, Vector256<int>.Zero), Vector256.Create(255));
    }
}
