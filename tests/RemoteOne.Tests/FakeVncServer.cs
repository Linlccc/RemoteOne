using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace RemoteOne.Tests;

/// <summary>只够测试用的 VNC 服务器：默认接受一个客户端，按脚本发送画面更新，并记录收到的输入。</summary>
sealed class FakeVncServer : IDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly MemoryStream _zlibOutput = new();
    readonly ZLibStream _zlib;
    TcpClient? _current;
    readonly TaskCompletionSource<NetworkStream> _client = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeVncServer()
    {
        _zlib = new ZLibStream(_zlibOutput, CompressionLevel.Fastest);
        _listener.Start();
        Completion = Task.Run(async () =>
        {
            for (int i = 0; i == 0 || i < MaxClients; i++) await ServeAsync();
        });
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Version { get; init; } = "003.008";
    public byte Security { get; init; } = 1;
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";
    public int Width { get; init; } = 100;
    public int Height { get; init; } = 80;
    public Task Completion { get; }
    public int MaxClients { get; init; } = 1;

    public void DropClient() => _current!.Dispose();

    /// <summary>收到的按键（keysym，是否按下）与指针（按钮掩码，x，y）。</summary>
    public BlockingCollection<(uint Keysym, bool Down)> Keys { get; } = [];
    public BlockingCollection<(int Mask, int X, int Y)> Pointers { get; } = [];
    public BlockingCollection<bool> UpdateRequests { get; } = [];

    /// <summary>收到的剪贴板消息；扩展格式时 Extended 为 true，内容以 4 字节标志开头。</summary>
    public BlockingCollection<(bool Extended, byte[] Body)> CutTexts { get; } = [];
    public BlockingCollection<int[]> Encodings { get; } = [];

    async Task ServeAsync()
    {
        using var client = await _listener.AcceptTcpClientAsync();
        _current = client;
        var s = client.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes($"RFB {Version}\n"));
        string reply = Encoding.ASCII.GetString(await Read(s, 12));
        int minor = reply[10] - '0';

        if (minor == 3) await s.WriteAsync(new byte[] { 0, 0, 0, Security });
        else
        {
            await s.WriteAsync(new byte[] { 1, Security });
            Assert.Equal(Security, (await Read(s, 1))[0]);
        }

        bool accepted = Security switch
        {
            2 => await CheckVncPassword(s),
            30 => await CheckAppleCredentials(s),
            _ => true,
        };
        if (Security != 1 || minor == 8)
        {
            await s.WriteAsync(new byte[] { 0, 0, 0, accepted ? (byte)0 : (byte)1 });
            if (!accepted)
            {
                if (minor == 8) await s.WriteAsync(new byte[] { 0, 0, 0, 3, (byte)'b', (byte)'a', (byte)'d' });
                return;
            }
        }

        await Read(s, 1);
        var init = new byte[24 + 4];
        BinaryPrimitives.WriteUInt16BigEndian(init, (ushort)Width);
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), (ushort)Height);
        BinaryPrimitives.WriteUInt32BigEndian(init.AsSpan(20), 4);
        "test"u8.CopyTo(init.AsSpan(24));
        await s.WriteAsync(init);
        _client.TrySetResult(s);

        try
        {
            while (true)
            {
                switch ((await Read(s, 1))[0])
                {
                    case 0: await Read(s, 19); break;
                    case 2:
                        int n = BinaryPrimitives.ReadUInt16BigEndian((await Read(s, 3)).AsSpan(1));
                        byte[] list = await Read(s, n * 4);
                        Encodings.Add([.. Enumerable.Range(0, n).Select(i => BinaryPrimitives.ReadInt32BigEndian(list.AsSpan(i * 4)))]);
                        break;
                    case 3: UpdateRequests.Add((await Read(s, 9))[0] == 1); break;
                    case 4:
                        byte[] k = await Read(s, 7);
                        Keys.Add((BinaryPrimitives.ReadUInt32BigEndian(k.AsSpan(3)), k[0] == 1));
                        break;
                    case 5:
                        byte[] p = await Read(s, 5);
                        Pointers.Add((p[0], BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(1)), BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(3))));
                        break;
                    case 6:
                        int length = BinaryPrimitives.ReadInt32BigEndian((await Read(s, 7)).AsSpan(3));
                        CutTexts.Add((length < 0, await Read(s, Math.Abs(length))));
                        break;
                    case var other: throw new InvalidDataException($"客户端消息 {other}");
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    static async Task<byte[]> Read(Stream s, int n)
    {
        var b = new byte[n];
        await s.ReadExactlyAsync(b);
        return b;
    }

    async Task<bool> CheckVncPassword(NetworkStream s)
    {
        byte[] challenge = RandomNumberGenerator.GetBytes(16);
        await s.WriteAsync(challenge);
        byte[] response = await Read(s, 16);
        var key = new byte[8];
        var pw = Encoding.ASCII.GetBytes(Password);
        for (int i = 0; i < Math.Min(8, pw.Length); i++)
            for (int bit = 0; bit < 8; bit++)
                if ((pw[i] & (1 << bit)) != 0) key[i] |= (byte)(0x80 >> bit);
        using var des = DES.Create();
        des.Key = key;
        return des.DecryptEcb(response, PaddingMode.None).AsSpan().SequenceEqual(challenge);
    }

    async Task<bool> CheckAppleCredentials(NetworkStream s)
    {
        // RFC 2409 第一组 768 位素数
        byte[] prime = Convert.FromHexString("FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD"
            + "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A63A3620FFFFFFFFFFFFFFFF");
        var p = new BigInteger(prime, true, true);
        var secret = new BigInteger(RandomNumberGenerator.GetBytes(prime.Length), true, true);
        await s.WriteAsync(new byte[] { 0, 2, 0, (byte)prime.Length });
        await s.WriteAsync(prime);
        await s.WriteAsync(Pad(BigInteger.ModPow(2, secret, p), prime.Length));
        byte[] cipher = await Read(s, 128), peer = await Read(s, prime.Length);
        using var aes = Aes.Create();
        aes.Key = MD5.HashData(Pad(BigInteger.ModPow(new BigInteger(peer, true, true), secret, p), prime.Length));
        byte[] plain = aes.DecryptEcb(cipher, PaddingMode.None);
        return Field(plain.AsSpan(0, 64)) == Username && Field(plain.AsSpan(64)) == Password;

        static string Field(ReadOnlySpan<byte> f) => Encoding.UTF8.GetString(f[..f.IndexOf((byte)0)]);
        static byte[] Pad(BigInteger v, int n)
        {
            byte[] b = v.ToByteArray(true, true);
            return [.. new byte[n - b.Length], .. b];
        }
    }

    // ---------------------------------------------------------------- 画面

    public static byte[] Rect(int x, int y, int w, int h, int encoding, byte[] body)
    {
        var r = new byte[12 + body.Length];
        BinaryPrimitives.WriteUInt16BigEndian(r, (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(2), (ushort)y);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(4), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(6), (ushort)h);
        BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(8), encoding);
        body.CopyTo(r, 12);
        return r;
    }

    public static byte[] Raw(int x, int y, int w, int h, Func<int, int, uint> color)
    {
        var body = new byte[w * h * 4];
        for (int row = 0; row < h; row++)
            for (int col = 0; col < w; col++)
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan((row * w + col) * 4), color(x + col, y + row));
        return Rect(x, y, w, h, 0, body);
    }

    /// <summary>把已编码的区块数据压进会话级 zlib 流。</summary>
    public byte[] Zrle(int x, int y, int w, int h, byte[] tiles)
    {
        _zlibOutput.SetLength(0);
        _zlib.Write(tiles);
        _zlib.Flush();
        byte[] data = _zlibOutput.ToArray();
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        return Rect(x, y, w, h, 16, [.. length, .. data]);
    }

    public async Task SendUpdateAsync(params byte[][] rects)
    {
        var s = await _client.Task;
        await s.WriteAsync(new byte[] { 0, 0, (byte)(rects.Length >> 8), (byte)rects.Length });
        foreach (byte[] r in rects) await s.WriteAsync(r);
    }

    public async Task SendCutTextAsync(byte[] body, bool extended = false)
    {
        var m = new byte[8 + body.Length];
        m[0] = 3;
        BinaryPrimitives.WriteInt32BigEndian(m.AsSpan(4), extended ? -body.Length : body.Length);
        body.CopyTo(m, 8);
        await (await _client.Task).WriteAsync(m);
    }

    public void Dispose()
    {
        _listener.Stop();
        _zlib.Dispose();
    }
}
