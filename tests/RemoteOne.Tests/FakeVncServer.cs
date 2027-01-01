using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using RemoteOne.Core.Vnc;

namespace RemoteOne.Tests;

/// <summary>只够测试用的 VNC 服务器：默认接受一个客户端，按脚本发送画面更新，并记录收到的输入。</summary>
sealed class FakeVncServer : IDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly MemoryStream _zlibOutput = new();
    readonly ZLibStream _zlib;
    TcpClient? _current;
    readonly TaskCompletionSource<Stream> _client = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeVncServer()
    {
        _zlib = new ZLibStream(_zlibOutput, CompressionLevel.Fastest);
        _listener.Start();
        Completion = Task.Run(async () =>
        {
            for (int i = 0; i == 0 || i < MaxClients; i++)
            {
                try { await ServeAsync(); }
                catch (IOException) when (i < MaxClients - 1) { } // 客户端中途断开，等下一个
            }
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

    /// <summary>设置后额外提供 VeNCrypt（类型 19）和这些子类型，X509 子类型用自签名证书。</summary>
    public int[]? VeNCrypt { get; init; }

    /// <summary>设置后像 Mac 一样报 003.889，并额外提供类型 33，用这把密钥登录和加密。</summary>
    public RSA? MacKey { get; init; }
    /// <summary>为 false 时收到加密请求不理会。</summary>
    public bool AnswersEncryption { get; init; } = true;
    /// <summary>收到过用户名和密码。</summary>
    public bool ReceivedCredentials { get; private set; }
    /// <summary>加密之前收到的其他消息的类型。</summary>
    public ConcurrentQueue<byte> PlainMessages { get; } = [];
    byte[] _loginKey = [];

    /// <summary>加密握手的结果：null 表示客户端没有选择加密。</summary>
    public int? ChosenSubtype { get; private set; }
    public int Connections { get; private set; }
    public bool Shared { get; private set; }

    /// <summary>收到的同步消息、主动发送开关和带键码的按键，都不含类型字节。</summary>
    public BlockingCollection<byte[]> Fences { get; } = [];
    public BlockingCollection<byte[]> Continuous { get; } = [];
    public BlockingCollection<byte[]> KeyCodes { get; } = [];

    public void DropClient() => _current!.Dispose();

    /// <summary>收到的按键（keysym，是否按下）与指针（按钮掩码，x，y）。</summary>
    public BlockingCollection<(uint Keysym, bool Down)> Keys { get; } = [];
    public BlockingCollection<(int Mask, int X, int Y)> Pointers { get; } = [];
    public BlockingCollection<byte[]> PixelFormats { get; } = [];
    /// <summary>苹果的主动发送开关。</summary>
    public BlockingCollection<bool> Pushes { get; } = [];
    public BlockingCollection<bool> UpdateRequests { get; } = [];

    /// <summary>收到的改尺寸请求和其中那块屏幕的 16 字节描述。</summary>
    public BlockingCollection<(int Width, int Height, byte[] Screen)> DesktopSizes { get; } = [];

    /// <summary>收到的剪贴板消息；扩展格式时 Extended 为 true，内容以 4 字节标志开头。</summary>
    public BlockingCollection<(bool Extended, byte[] Body)> CutTexts { get; } = [];
    public BlockingCollection<int[]> Encodings { get; } = [];

    async Task ServeAsync()
    {
        using var client = await _listener.AcceptTcpClientAsync();
        _current = client;
        Connections++;
        Stream s = client.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes($"RFB {(MacKey is null ? Version : "003.889")}\n"));
        string reply = Encoding.ASCII.GetString(await Read(s, 12));
        int minor = reply[10] - '0';

        byte security = Security;
        if (VeNCrypt is not null)
        {
            await s.WriteAsync(new byte[] { 2, 19, Security });
            if ((await Read(s, 1))[0] == 19)
            {
                await s.WriteAsync(new byte[] { 0, 2 });
                Assert.Equal(new byte[] { 0, 2 }, await Read(s, 2));
                await s.WriteAsync(new byte[] { 0, (byte)VeNCrypt.Length });
                foreach (int subtype in VeNCrypt) await s.WriteAsync(new byte[] { 0, 0, (byte)(subtype >> 8), (byte)subtype });
                var choice = new byte[4];
                if (await s.ReadAtLeastAsync(choice, 4, throwOnEndOfStream: false) < 4) return; // 没有能用的子类型
                ChosenSubtype = BinaryPrimitives.ReadInt32BigEndian(choice);
                await s.WriteAsync(new byte[] { 1 });
                var tls = new System.Net.Security.SslStream(s);
                using var certificate = TestCertificate.Create();
                await tls.AuthenticateAsServerAsync(certificate);
                s = tls;
                security = ChosenSubtype switch { 260 => 1, 261 => 2, _ => 0 };
            }
        }
        else if (MacKey is not null)
        {
            await s.WriteAsync(new byte[] { 2, Security, 33 });
            security = (await Read(s, 1))[0];
        }
        else if (minor == 3) await s.WriteAsync(new byte[] { 0, 0, 0, Security });
        else
        {
            await s.WriteAsync(new byte[] { 1, Security });
            Assert.Equal(Security, (await Read(s, 1))[0]);
        }

        bool accepted = security switch
        {
            0 => await CheckPlainCredentials(s),
            2 => await CheckVncPassword(s),
            30 => await CheckAppleCredentials(s),
            33 => await CheckMacCredentials(s),
            _ => true,
        };
        if (security != 1 || minor == 8)
        {
            await s.WriteAsync(new byte[] { 0, 0, 0, accepted ? (byte)0 : (byte)1 });
            if (!accepted)
            {
                if (security == 33) // 和真的 Mac 一样，不给原因也不断开
                {
                    await s.ReadAtLeastAsync(new byte[1], 1, throwOnEndOfStream: false);
                    return;
                }
                if (minor == 8) await s.WriteAsync(new byte[] { 0, 0, 0, 3, (byte)'b', (byte)'a', (byte)'d' });
                return;
            }
        }

        Shared = (await Read(s, 1))[0] == 1;
        var init = new byte[24 + 4];
        BinaryPrimitives.WriteUInt16BigEndian(init, (ushort)Width);
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), (ushort)Height);
        BinaryPrimitives.WriteUInt32BigEndian(init.AsSpan(20), 4);
        "test"u8.CopyTo(init.AsSpan(24));
        await s.WriteAsync(init);
        bool encrypts = security == 33;
        if (!encrypts) _client.TrySetResult(s);

        try
        {
            while (true)
            {
                byte type = (await Read(s, 1))[0];
                if (encrypts && s is not AppleSecureStream && type is not (0 or 2 or 18)) PlainMessages.Enqueue(type);
                switch (type)
                {
                    case 18 when encrypts:
                        byte[] request = await Read(s, 7);
                        if (request[2] == 1)
                        {
                            Assert.Equal(new byte[] { 0, 0, 1, 0, 1, 0, 1 }, request);
                            Assert.Equal(new byte[] { 0, 0, 0, 1 }, await Read(s, 4));
                            Assert.Contains(1103, Encodings.Take());
                            if (!AnswersEncryption) break;
                            using var aes = Aes.Create();
                            aes.Key = _loginKey;
                            _session = RandomNumberGenerator.GetBytes(32);
                            await s.WriteAsync(new byte[] { 0, 0, 0, 1 });
                            await s.WriteAsync(Rect(0, 0, 0, 0, 1103, [0, 0, 0, 1, .. aes.EncryptEcb(_session, PaddingMode.None)]));
                        }
                        else
                        {
                            Assert.Equal(new byte[] { 0, 0, 2, 0, 1, 0, 0 }, request);
                            s = new AppleSecureStream(s, s, _session[..16], _session[16..]);
                            _client.TrySetResult(s);
                        }
                        break;
                    case 0: PixelFormats.Add((await Read(s, 19))[3..]); break;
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
                    case 9: Pushes.Add((await Read(s, 15))[2] == 1); break;
                    case 150: Continuous.Add(await Read(s, 9)); break;
                    case 248:
                        byte[] fence = await Read(s, 8);
                        Fences.Add([.. fence, .. await Read(s, fence[7])]);
                        break;
                    case 255: KeyCodes.Add(await Read(s, 11)); break;
                    case 251:
                        byte[] size = await Read(s, 23);
                        DesktopSizes.Add((BinaryPrimitives.ReadUInt16BigEndian(size.AsSpan(1)), BinaryPrimitives.ReadUInt16BigEndian(size.AsSpan(3)), size[7..23]));
                        break;
                    case var other: throw new InvalidDataException($"客户端消息 {other}");
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    byte[] _session = [];

    async Task<bool> CheckMacCredentials(Stream s)
    {
        Assert.Equal(new byte[] { 0, 0, 0, 10, 1, 0, (byte)'R', (byte)'S', (byte)'A', (byte)'1', 0, 0, 0, 0 }, await Read(s, 14));
        byte[] key = MacKey!.ExportSubjectPublicKeyInfo();
        await s.WriteAsync((byte[])[0, 0, (byte)((key.Length + 7) >> 8), (byte)(key.Length + 7), 0, 1, 0, 0, (byte)(key.Length >> 8), (byte)key.Length, .. key, 0]);
        int length = BinaryPrimitives.ReadInt32BigEndian(await Read(s, 4));
        byte[] body = await Read(s, length);
        ReceivedCredentials = true;
        Assert.Equal(new byte[] { 1, 0, (byte)'R', (byte)'S', (byte)'A', (byte)'1', 0, 1 }, body[..8]);
        Assert.Equal(length - 138, BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(136)));
        _loginKey = MacKey.Decrypt(body[138..], RSAEncryptionPadding.Pkcs1);
        using var aes = Aes.Create();
        aes.Key = _loginKey;
        byte[] plain = aes.DecryptEcb(body[8..136], PaddingMode.None);
        await s.WriteAsync(new byte[] { 0, 0, 0, 2, 0, 0 });
        return Field(plain.AsSpan(0, 64)) == Username && Field(plain.AsSpan(64)) == Password;
    }

    static string Field(ReadOnlySpan<byte> f) => Encoding.UTF8.GetString(f[..f.IndexOf((byte)0)]);

    static async Task<byte[]> Read(Stream s, int n)
    {
        var b = new byte[n];
        await s.ReadExactlyAsync(b);
        return b;
    }

    async Task<bool> CheckPlainCredentials(Stream s)
    {
        byte[] lengths = await Read(s, 8);
        string user = Encoding.UTF8.GetString(await Read(s, BinaryPrimitives.ReadInt32BigEndian(lengths)));
        return user == Username && Encoding.UTF8.GetString(await Read(s, BinaryPrimitives.ReadInt32BigEndian(lengths.AsSpan(4)))) == Password;
    }

    async Task<bool> CheckVncPassword(Stream s)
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

    async Task<bool> CheckAppleCredentials(Stream s)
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

    /// <summary>Tight 矩形：控制字节和它后面的内容。</summary>
    public static byte[] Tight(int x, int y, int w, int h, params byte[] body) => Rect(x, y, w, h, 7, body);

    /// <summary>只发更新的开头，矩形由 <see cref="SendRectAsync"/> 另外发。</summary>
    public async Task BeginUpdateAsync(byte rects) => await (await _client.Task).WriteAsync(new byte[] { 0, 0, 0, rects });

    public async Task SendRawAsync(byte[] message) => await (await _client.Task).WriteAsync(message);

    public async Task SendRectAsync(byte[] rect) => await (await _client.Task).WriteAsync(rect);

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
