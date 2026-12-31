using System.Buffers.Binary;

namespace RemoteOne.Core.Rdp;

/// <summary>图形管线用的解压（RDP 8.0，MS-RDPEGFX 3.1.9.1）。历史缓冲在整个连接期间有效，所以报文要按顺序逐个解压。</summary>
internal sealed class GraphicsBulk
{
    const int HistorySize = 2_500_000;
    const int MaxOutput = 256 << 20;
    const byte Single = 0xE0, Multipart = 0xE1, Compressed = 0x20;

    /// <summary>匹配距离：前缀长度、前缀、附加位数、起始值。</summary>
    static readonly (int Length, int Prefix, int Bits, int Base)[] Distances =
    [
        (5, 0b10001, 5, 0), (5, 0b10010, 7, 32), (5, 0b10011, 9, 160), (5, 0b10100, 10, 672), (5, 0b10101, 12, 1_696),
        (6, 0b101100, 14, 5_792), (6, 0b101101, 15, 22_176), (7, 0b1011100, 18, 54_944), (7, 0b1011101, 20, 317_088),
        (8, 0b10111100, 20, 1_365_664), (8, 0b10111101, 21, 2_414_240),
        (9, 0b101111100, 22, 4_511_392), (9, 0b101111101, 23, 8_705_696), (9, 0b101111110, 24, 17_094_304),
    ];

    /// <summary>常见字节的短编码：前缀长度、前缀、字节。</summary>
    static readonly (int Length, int Prefix, byte Value)[] Literals =
    [
        (5, 0b11000, 0x00), (5, 0b11001, 0x01), (6, 0b110100, 0x02), (6, 0b110101, 0x03), (6, 0b110110, 0xFF),
        (7, 0b1101110, 0x04), (7, 0b1101111, 0x05), (7, 0b1110000, 0x06), (7, 0b1110001, 0x07), (7, 0b1110010, 0x08),
        (7, 0b1110011, 0x09), (7, 0b1110100, 0x0A), (7, 0b1110101, 0x0B), (7, 0b1110110, 0x3A), (7, 0b1110111, 0x3B),
        (7, 0b1111000, 0x3C), (7, 0b1111001, 0x3D), (7, 0b1111010, 0x3E), (7, 0b1111011, 0x3F), (7, 0b1111100, 0x40),
        (7, 0b1111101, 0x80), (8, 0b11111100, 0x0C), (8, 0b11111101, 0x38), (8, 0b11111110, 0x39), (8, 0b11111111, 0x66),
    ];

    readonly byte[] _history = new byte[HistorySize];
    int _position;
    byte[] _output = [];
    int _length;

    /// <summary>返回的内容在下一次调用前有效。</summary>
    public ReadOnlySpan<byte> Decompress(ReadOnlySpan<byte> data)
    {
        _length = 0;
        if (data.Length < 2) throw Invalid();
        if (data[0] == Single) Segment(data[1..]);
        else if (data[0] == Multipart && data.Length >= 7)
        {
            int count = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
            var rest = data[7..];
            for (int i = 0; i < count; i++)
            {
                if (rest.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(rest) is var size && (size == 0 || size > rest.Length - 4)) throw Invalid();
                Segment(rest.Slice(4, (int)size));
                rest = rest[(4 + (int)size)..];
            }
            if (_length != BinaryPrimitives.ReadUInt32LittleEndian(data[3..])) throw Invalid();
        }
        else throw Invalid();
        return _output.AsSpan(0, _length);
    }

    void Segment(ReadOnlySpan<byte> segment)
    {
        var data = segment[1..];
        if ((segment[0] & Compressed) == 0)
        {
            Append(data);
            return;
        }
        if (data.IsEmpty) return;
        var bits = new BitReader(data[..^1], data[^1] & 7); // 最后一个字节说明前面多出几位
        while (bits.Remaining > 0)
        {
            if (bits.Read(1) == 0) Append((byte)bits.Read(8));
            else if (!ReadLiteral(ref bits)) ReadMatch(ref bits, data[..^1]);
        }
        if (bits.Overrun) throw Invalid();
    }

    bool ReadLiteral(ref BitReader bits)
    {
        if (bits.Peek(1) == 0) return false; // 前缀 10 开头的是匹配
        foreach (var (length, prefix, value) in Literals)
        {
            if (bits.Peek(length - 1) != (prefix & (1 << (length - 1)) - 1)) continue;
            bits.Skip(length - 1);
            Append(value);
            return true;
        }
        throw Invalid();
    }

    void ReadMatch(ref BitReader bits, ReadOnlySpan<byte> data)
    {
        int distance = -1;
        foreach (var (length, prefix, extra, start) in Distances)
        {
            if (bits.Peek(length - 1) != (prefix & (1 << (length - 1)) - 1)) continue;
            bits.Skip(length - 1);
            distance = start + bits.Read(extra);
            break;
        }
        if (distance is < 0 or > HistorySize) throw Invalid();
        if (distance == 0) // 一段没有压缩的内容，从整字节开始
        {
            int count = bits.Read(15);
            int start = bits.AlignToByte();
            if (count > data.Length - start) throw Invalid();
            Append(data.Slice(start, count));
            bits.Skip(count * 8);
            return;
        }
        int ones = 0;
        while (bits.Read(1) == 1)
            if (++ones > 24) throw Invalid();
        int copy = ones == 0 ? 3 : (1 << (ones + 1)) + bits.Read(ones + 1);
        if (bits.Overrun) throw Invalid();
        Reserve(copy);
        int from = _position - distance;
        if (from < 0) from += HistorySize;
        for (int i = 0; i < copy; i++) // 可以和正在写的内容重叠，所以逐字节复制
        {
            byte value = _history[from];
            if (++from == HistorySize) from = 0;
            _output[_length++] = value;
            Remember(value);
        }
    }

    void Remember(byte value)
    {
        _history[_position] = value;
        if (++_position == HistorySize) _position = 0;
    }

    void Append(byte value)
    {
        Reserve(1);
        _output[_length++] = value;
        Remember(value);
    }

    void Append(ReadOnlySpan<byte> data)
    {
        Reserve(data.Length);
        data.CopyTo(_output.AsSpan(_length));
        _length += data.Length;
        if (data.Length > HistorySize) data = data[^HistorySize..];
        int first = Math.Min(data.Length, HistorySize - _position);
        data[..first].CopyTo(_history.AsSpan(_position));
        data[first..].CopyTo(_history);
        _position = (_position + data.Length) % HistorySize;
    }

    void Reserve(int count)
    {
        if (count > MaxOutput - _length) throw Invalid();
        if (_output.Length < _length + count) Array.Resize(ref _output, Math.Max(_output.Length * 2, _length + count));
    }

    static RemoteSessionException Invalid() => new("服务器发来的画面数据无法解压");
}

/// <summary>从高位开始逐位读取。读过头时得到 0，由 <see cref="Overrun"/> 说明。</summary>
internal ref struct BitReader(ReadOnlySpan<byte> data, int unusedBits = 0)
{
    readonly ReadOnlySpan<byte> _data = data;
    readonly int _end = data.Length * 8 - unusedBits;
    int _position;

    public readonly int Remaining => Math.Max(0, _end - _position);
    public readonly bool Overrun => _position > _end;

    /// <param name="count">0 到 24。</param>
    public readonly int Peek(int count)
    {
        int at = _position >> 3;
        uint window = 0;
        if (at + 4 <= _data.Length) window = BinaryPrimitives.ReadUInt32BigEndian(_data[at..]);
        else
            for (int i = 0; i < 4; i++) window = window << 8 | (at + i < _data.Length ? _data[at + i] : 0u);
        return count == 0 ? 0 : (int)(window << (_position & 7) >> 32 - count);
    }

    public void Skip(int count) => _position += count;

    public int Read(int count)
    {
        if (count > 24) return Read(count - 16) << 16 | Read(16);
        int value = Peek(count);
        _position += count;
        return value;
    }

    /// <summary>数出接下来有几个连续的 <paramref name="bit"/>，停在第一个不同的位上。</summary>
    public int Count(int bit)
    {
        int count = 0;
        uint flip = bit == 0 ? 0u : 0xFFFFFF;
        while (Remaining > 0)
        {
            uint value = (uint)Peek(24) ^ flip;
            int run = Math.Min(value == 0 ? 24 : System.Numerics.BitOperations.LeadingZeroCount(value) - 8, Remaining);
            count += run;
            _position += run;
            if (run < 24) break;
        }
        return count;
    }

    /// <summary>跳到下一个整字节，返回它的位置。</summary>
    public int AlignToByte()
    {
        _position = (_position + 7) & ~7;
        return _position >> 3;
    }
}
