using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RemoteOne.Core.Vnc;

/// <summary>
/// 苹果“屏幕共享”对整个连接的加密。算法由协议规定：每个包是 2 字节长度加 AES-128-CBC 密文，
/// 明文是 2 字节长度、数据、补齐和 SHA-1（包的序号加前面的全部明文）。收发各自连续计数和接续 IV，所以包不能被改动、重放或调换。
/// 同一时间只能有一个读和一个写。
/// </summary>
internal sealed class AppleSecureStream(Stream input, Stream output, byte[] key, byte[] iv) : Stream
{
    const int Block = 16, MacLength = SHA1.HashSizeInBytes, Overhead = 2 + MacLength, MaxData = ushort.MaxValue / Block * Block - Overhead;

    readonly Aes _reader = CreateAes(key), _writer = CreateAes(key);
    byte[] _readIv = iv, _writeIv = iv, _plain = [];
    uint _received, _sent;
    int _position, _end;

    static Aes CreateAes(byte[] key)
    {
        var aes = Aes.Create();
        aes.Key = key;
        return aes;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0) return 0;
        while (_position == _end) await ReadPacketAsync(ct);
        int count = Math.Min(buffer.Length, _end - _position);
        _plain.AsMemory(_position, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    async Task ReadPacketAsync(CancellationToken ct)
    {
        var header = new byte[2];
        await input.ReadExactlyAsync(header, ct);
        int length = BinaryPrimitives.ReadUInt16BigEndian(header);
        if (length < Overhead || length % Block != 0) throw Corrupted();
        var packet = new byte[length];
        await input.ReadExactlyAsync(packet, ct);

        byte[] plain = _reader.DecryptCbc(packet, _readIv, PaddingMode.None);
        _readIv = packet[^Block..];
        var body = plain.AsSpan(0, length - MacLength);
        int count = BinaryPrimitives.ReadUInt16BigEndian(body);
        if (!CryptographicOperations.FixedTimeEquals(Mac(_received++, body), plain.AsSpan(body.Length)) || count > body.Length - 2) throw Corrupted();
        (_plain, _position, _end) = (plain, 2, 2 + count);
    }

    static RemoteSessionException Corrupted() => new("加密数据校验失败，可能在传输中被改动，已断开");

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        while (buffer.Length > 0)
        {
            int count = Math.Min(buffer.Length, MaxData), length = (count + Overhead + Block - 1) / Block * Block;
            var plain = new byte[length];
            BinaryPrimitives.WriteUInt16BigEndian(plain, (ushort)count);
            buffer[..count].CopyTo(plain.AsMemory(2));
            Mac(_sent++, plain.AsSpan(0, length - MacLength)).CopyTo(plain, length - MacLength);

            var packet = new byte[2 + length];
            BinaryPrimitives.WriteUInt16BigEndian(packet, (ushort)length);
            _writer.EncryptCbc(plain, _writeIv, packet.AsSpan(2), PaddingMode.None);
            _writeIv = packet[^Block..];
            await output.WriteAsync(packet, ct);
            buffer = buffer[count..];
        }
    }

    static byte[] Mac(uint sequence, ReadOnlySpan<byte> body)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, sequence);
        hash.AppendData(number);
        hash.AppendData(body);
        return hash.GetHashAndReset();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _reader.Dispose();
            _writer.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
