using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace RemoteOne.Core.Vnc;

/// <summary>VNC（RFB 3.3 / 3.7 / 3.8，RFC 6143）客户端。</summary>
/// <param name="identity">核对加密连接的证书；为 null 时不使用加密。</param>
/// <param name="requireEncryption">服务器不支持加密时拒绝连接。</param>
/// <param name="resizeRemote">让远端桌面跟随窗口改变尺寸。</param>
/// <param name="highColor">用 16 位色传画面：数据少一些，画面更流畅，但渐变处会有色带。</param>
public sealed class VncSession(
    string host, int port, Credentials credentials, bool syncClipboard = true,
    ServerIdentity? identity = null, bool requireEncryption = false, bool resizeRemote = false, bool highColor = false) : DesktopSession(PixelOrder.Bgra)
{
    const int EncodingRaw = 0, EncodingCopyRect = 1, EncodingZrle = 16, EncodingMvs = 1011, EncodingAppleKey = 1103, EncodingCursor = -239, EncodingDesktopSize = -223, EncodingExtendedDesktopSize = -308,
        EncodingExtendedClipboard = unchecked((int)0xC0A1E5CE);
    const byte SecurityNone = 1, SecurityVnc = 2, SecurityVeNCrypt = 19, SecurityApple = 30, SecurityAppleRsa = 33;
    // VeNCrypt 的子类型。只用带证书的 X509 系列：TLS 系列（257-259）是匿名握手，.NET 不支持，也防不了冒充
    const int VeNCryptPlain = 256, VeNCryptX509None = 260, VeNCryptX509Vnc = 261, VeNCryptX509Plain = 262;
    const int MaxMessage = 64 << 20, MaxText = 1 << 20, MaxClipboard = 8 << 20;
    const int WheelNotch = 120, MinDesktop = 200, MaxDesktop = 8192;
    static readonly TimeSpan ReasonTimeout = TimeSpan.FromSeconds(1);
    static readonly TimeSpan PushTimeout = TimeSpan.FromSeconds(2);
    static readonly TimeSpan ResizeDelay = TimeSpan.FromMilliseconds(400);

    readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    readonly byte[] _small = new byte[16];
    volatile MvsDecoder? _mvs; // 对方是 Mac 时才有值；解码出错后去掉，改用其他编码
    long _lastUpdate;
    byte[]? _loginKey, _sessionKey; // Mac 的加密：登录时商定的密钥；服务器用它加密后发来的会话密钥
    Stream _stream = Stream.Null, _output = Stream.Null;
    bool _tryEncryption = identity is not null;
    readonly Lock _resizeGate = new();
    (uint Id, uint Flags)? _remoteScreen; // 服务器支持改尺寸时才有值
    (int Width, int Height)? _wantedSize;
    CancellationTokenSource? _resizeDelay;
    volatile bool _ready;
    static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
    readonly Lock _clipboardGate = new();
    uint _serverClipboard; // 服务器声明的扩展剪贴板能力，0 表示不支持
    string? _clipboardText;
    byte _buttons;
    int _wheelX, _wheelY;

    /// <summary>服务器支持 VeNCrypt，但没有我们能用的子类型。要重新连接才能改选其他认证方式。</summary>
    sealed class EncryptionUnavailableException : Exception;

    protected override async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        try { await RunConnectionAsync(cancellationToken); }
        catch (EncryptionUnavailableException e)
        {
            if (requireEncryption) throw new RemoteSessionException("服务器没有提供带证书的加密方式，已取消连接", e);
            _tryEncryption = false;
            await RunConnectionAsync(cancellationToken);
        }
    }

    async Task RunConnectionAsync(CancellationToken cancellationToken)
    {
        using var client = await ConnectTcpAsync(host, port, cancellationToken);
        await using var network = client.GetStream();
        (_stream, _output) = (new BufferedStream(network, 64 * 1024), network);

        string name;
        using var zrle = new ZrleDecoder(highColor);
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(ConnectTimeout);
            try { name = await HandshakeAsync(timeout, zrle, cancellationToken); }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RemoteSessionException("VNC 握手超时，对方可能不是 VNC 服务", e);
            }
        }

        _ready = true;
        Raise(new SessionConnected(name));
        RequestAll();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pushes = KeepPushingAsync(stop.Token);
        var writer = WriteLoopAsync(_output, stop.Token);
        var reader = ReadLoopAsync(zrle, stop.Token);
        try { await await Task.WhenAny(reader, writer); }
        finally
        {
            _ready = false;
            await stop.CancelAsync();
            await Task.WhenAll(reader, writer, pushes).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // ---------------------------------------------------------------- 握手

    async Task<string> HandshakeAsync(CancellationTokenSource timeout, ZrleDecoder zrle, CancellationToken sessionToken)
    {
        var ct = timeout.Token;
        string banner = Encoding.ASCII.GetString(await ReadAsync(12, ct));
        if (!banner.StartsWith("RFB ", StringComparison.Ordinal) || !int.TryParse(banner.AsSpan(4, 3), out int major)
            || !int.TryParse(banner.AsSpan(8, 3), out int minor) || major < 3)
            throw new RemoteSessionException("对方不是 VNC 服务");
        _mvs = (major, minor) == (3, 889) ? new() : null;
        // macOS 报 003.889，RealVNC 可能报 004/005，都兼容 3.8
        int version = major > 3 || minor >= 8 ? 8 : minor == 7 ? 7 : 3;
        await _output.WriteAsync(Encoding.ASCII.GetBytes($"RFB 003.00{version}\n"), ct);

        int security = await NegotiateSecurityAsync(version, timeout);
        if (security == SecurityVeNCrypt) security = await StartEncryptionAsync(timeout, sessionToken);
        switch (security)
        {
            case VeNCryptPlain:
                byte[] user = Encoding.UTF8.GetBytes(credentials.Username), password = Encoding.UTF8.GetBytes(credentials.Password);
                var plain = new byte[8 + user.Length + password.Length];
                BinaryPrimitives.WriteInt32BigEndian(plain, user.Length);
                BinaryPrimitives.WriteInt32BigEndian(plain.AsSpan(4), password.Length);
                user.CopyTo(plain, 8);
                password.CopyTo(plain, 8 + user.Length);
                await _output.WriteAsync(plain, ct);
                break;
            case SecurityVnc:
                byte[] challenge = await ReadAsync(16, ct);
                await _output.WriteAsync(VncAuthentication.EncryptChallenge(challenge, credentials.Password), ct);
                break;
            case SecurityAppleRsa:
                await AuthenticateMacAsync(timeout, sessionToken);
                break;
            case SecurityApple:
                int generator = await ReadUInt16Async(ct);
                int keyLength = await ReadUInt16Async(ct);
                if (keyLength is < 16 or > 1024) throw new RemoteSessionException("服务器给出的 DH 参数无效");
                byte[] prime = await ReadAsync(keyLength, ct), peer = await ReadAsync(keyLength, ct);
                await _output.WriteAsync(VncAuthentication.AppleResponse(generator, prime, peer, credentials.Username, credentials.Password), ct);
                break;
        }

        if ((security != SecurityNone || version == 8) && await ReadUInt32Async(ct) != 0)
        {
            string reason = version == 8 ? await ReadFailureReasonAsync(ct) : "";
            throw new RemoteSessionException(reason.Length > 0 ? $"认证失败：{reason}" : "认证失败，请检查用户名和密码");
        }

        await _output.WriteAsync(new byte[] { 1 }, ct); // 共享会话，不踢掉其他人
        int width = await ReadUInt16Async(ct), height = await ReadUInt16Async(ct);
        await ReadAsync(16, ct); // 服务器的像素格式，下面会改成我们的
        string name = await ReadTextAsync(ct);
        Framebuffer.Resize(width, height);

        // 位数、深度、小端、真彩；各通道最大值；R、G、B 位移（32 位时内存中即 B G R X）；3 字节填充
        byte[] format = highColor
            ? [16, 16, 0, 1, 0, 31, 0, 63, 0, 31, 11, 5, 0, 0, 0, 0]
            : [32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0];
        byte[] setFormat = [0, 0, 0, 0, .. format]; // SetPixelFormat
        await _output.WriteAsync(setFormat, ct);
        await _output.WriteAsync(SetEncodings(), ct);
        if (_loginKey is not null) await StartMacEncryptionAsync(zrle, ct, sessionToken);
        return name;
    }

    /// <summary>登录失败的原因。Mac 不按协议发送原因，也不断开，所以只等一小会儿。</summary>
    async Task<string> ReadFailureReasonAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ReasonTimeout);
        try { return await ReadTextAsync(limit.Token); }
        catch (Exception e) when (e is IOException || e is OperationCanceledException && !ct.IsCancellationRequested) { return ""; }
    }

    /// <summary>核对 Mac 的公钥后登录。返回前没有经过用户信任的服务器收不到密码。</summary>
    async Task AuthenticateMacAsync(CancellationTokenSource timeout, CancellationToken sessionToken)
    {
        var ct = timeout.Token;
        await _output.WriteAsync(VncAuthentication.AppleRsaRequest, ct);
        byte[] reply = await ReadAsync(CheckLength(await ReadUInt32Async(ct), MaxText), ct);
        int length = reply.Length < 6 ? 0 : BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(4));
        if (length == 0 || length > reply.Length - 6) throw new RemoteSessionException("Mac 给出的公钥无效");
        byte[] publicKey = reply[6..(6 + length)];
        using var rsa = RSA.Create();
        try { rsa.ImportSubjectPublicKeyInfo(publicKey, out _); }
        catch (CryptographicException e) { throw new RemoteSessionException("Mac 给出的公钥无效", e); }

        timeout.CancelAfter(Timeout.Infinite); // 等用户核对指纹，不能算进握手时限
        await identity!.VerifyMacKeyAsync(host, port, publicKey);
        timeout.CancelAfter(ConnectTimeout);

        await _output.WriteAsync(VncAuthentication.AppleRsaResponse(rsa, credentials.Username, credentials.Password, out _loginKey), ct);
        await SkipAsync(CheckLength(await ReadUInt32Async(ct), MaxText), ct);
    }

    /// <summary>
    /// 让 Mac 加密整个连接，完成后才开始传画面、按键和剪贴板。会话密钥由登录密钥保护，冒充者解不出登录密钥，也就通不过后面每个包的校验。
    /// </summary>
    async Task StartMacEncryptionAsync(ZrleDecoder zrle, CancellationToken ct, CancellationToken sessionToken)
    {
        await _output.WriteAsync(new byte[] { 18, 0, 0, 1, 0, 1, 0, 1, 0, 0, 0, 1 }, ct); // 请求加密全部数据，只有 AES-128 一种
        try { while (_sessionKey is null) await ReadMessageAsync(zrle, ct); }
        catch (OperationCanceledException e) when (!sessionToken.IsCancellationRequested)
        {
            throw new RemoteSessionException("Mac 没有启用加密，已取消连接", e);
        }
        await _output.WriteAsync(new byte[] { 18, 0, 0, 2, 0, 1, 0, 0 }, ct); // 确认，之后双方都用密文
        var (key, iv) = VncAuthentication.OpenSessionKey(_loginKey!, _sessionKey);
        _stream = _output = new AppleSecureStream(_stream, _output, key, iv);
        _loginKey = _sessionKey = null;
    }

    byte[] SetEncodings()
    {
        // 按优先顺序排列
        int[] encodings = [.. _mvs is null ? Array.Empty<int>() : [EncodingMvs],
            .. _loginKey is null ? Array.Empty<int>() : [EncodingAppleKey],
            EncodingZrle, EncodingCopyRect, EncodingRaw, EncodingCursor, EncodingDesktopSize, EncodingExtendedDesktopSize,
            .. syncClipboard ? [EncodingExtendedClipboard] : Array.Empty<int>()];
        var set = new byte[4 + encodings.Length * 4];
        set[0] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(set.AsSpan(2), (ushort)encodings.Length);
        for (int i = 0; i < encodings.Length; i++) BinaryPrimitives.WriteInt32BigEndian(set.AsSpan(4 + i * 4), encodings[i]);
        return set;
    }

    async Task<byte> NegotiateSecurityAsync(int version, CancellationTokenSource timeout)
    {
        var ct = timeout.Token;
        byte[] offered;
        if (version == 3)
        {
            uint type = await ReadUInt32Async(ct);
            offered = type == 0 ? [] : [(byte)Math.Min(type, 255)];
        }
        else
        {
            offered = await ReadAsync((await ReadAsync(1, ct))[0], ct);
        }
        if (offered.Length == 0) throw new RemoteSessionException("服务器拒绝连接：" + await ReadTextAsync(ct));

        byte chosen = ChooseSecurity(offered);
        if (chosen == SecurityAppleRsa) return chosen; // 选择要和后面的请求一起发，Mac 才会回应
        if (chosen != SecurityVeNCrypt && identity?.KnowsMac(host, port) == true)
        {
            timeout.CancelAfter(Timeout.Infinite);
            await identity.ConfirmWithoutEncryptionAsync(host, port);
            timeout.CancelAfter(ConnectTimeout);
        }
        if (version != 3) await _output.WriteAsync(new[] { chosen }, ct);
        return chosen;
    }

    /// <summary>VeNCrypt 0.2：选定子类型，换成 TLS 并核对证书。返回加密之后要做的认证。</summary>
    async Task<int> StartEncryptionAsync(CancellationTokenSource timeout, CancellationToken sessionToken)
    {
        var ct = timeout.Token;
        byte[] version = await ReadAsync(2, ct);
        if (version[0] == 0 && version[1] < 2) throw new EncryptionUnavailableException();
        await _output.WriteAsync(new byte[] { 0, 2 }, ct);
        if ((await ReadAsync(1, ct))[0] != 0) throw new EncryptionUnavailableException();
        var offered = new int[(await ReadAsync(1, ct))[0]];
        for (int i = 0; i < offered.Length; i++) offered[i] = (int)await ReadUInt32Async(ct);

        bool hasUser = credentials.Username.Length > 0, hasPassword = credentials.Password.Length > 0;
        int chosen = offered.Contains(VeNCryptX509Plain) && hasUser && hasPassword ? VeNCryptX509Plain
            : offered.Contains(VeNCryptX509Vnc) && hasPassword ? VeNCryptX509Vnc
            : offered.Contains(VeNCryptX509None) ? VeNCryptX509None
            : offered.Contains(VeNCryptX509Vnc) ? throw new RemoteSessionException("服务器需要密码")
            : offered.Contains(VeNCryptX509Plain) ? throw new RemoteSessionException("服务器需要用户名和密码")
            : throw new EncryptionUnavailableException();
        var choice = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(choice, chosen);
        await _output.WriteAsync(choice, ct);
        if ((await ReadAsync(1, ct))[0] != 1) throw new RemoteSessionException("服务器没有接受加密方式");

        // 核对证书可能要等用户回答，不能算进握手时限
        timeout.CancelAfter(Timeout.Infinite);
        var (tls, _) = await identity!.AuthenticateAsync(_output, host, port, ConnectTimeout, sessionToken);
        timeout.CancelAfter(ConnectTimeout);
        (_stream, _output) = (new BufferedStream(tls, 64 * 1024), tls);
        return chosen switch { VeNCryptX509Plain => VeNCryptPlain, VeNCryptX509Vnc => SecurityVnc, _ => SecurityNone };
    }

    byte ChooseSecurity(byte[] offered)
    {
        if (_tryEncryption && offered.Contains(SecurityVeNCrypt)) return SecurityVeNCrypt;
        bool hasUser = credentials.Username.Length > 0, hasPassword = credentials.Password.Length > 0;
        bool encryptedMac = identity is not null && _mvs is not null && offered.Contains(SecurityAppleRsa);
        if (encryptedMac && hasUser && hasPassword) return SecurityAppleRsa;
        if (requireEncryption)
            throw new RemoteSessionException(encryptedMac ? "加密连接 Mac 需要用户名和密码（Mac 的登录账户）" : "服务器不支持加密，已取消连接");
        if (offered.Contains(SecurityApple) && hasUser && hasPassword) return SecurityApple;
        if (offered.Contains(SecurityVnc) && hasPassword) return SecurityVnc;
        if (offered.Contains(SecurityNone)) return SecurityNone;
        if (offered.Contains(SecurityVnc)) throw new RemoteSessionException("服务器需要密码");
        if (offered.Contains(SecurityApple)) throw new RemoteSessionException("服务器需要用户名和密码（Mac 的登录账户）");
        throw new RemoteSessionException($"服务器只提供暂不支持的认证方式（类型 {string.Join("、", offered)}）");
    }

    // ---------------------------------------------------------------- 接收

    async Task ReadLoopAsync(ZrleDecoder zrle, CancellationToken ct)
    {
        while (true) await ReadMessageAsync(zrle, ct);
    }

    async Task ReadMessageAsync(ZrleDecoder zrle, CancellationToken ct)
    {
        byte type = (await ReadSmallAsync(1, ct)).Span[0];
        switch (type)
        {
            case 0:
                await ReadFramebufferUpdateAsync(zrle, ct);
                break;
            case 1: // SetColourMapEntries：真彩模式下没有意义
                await ReadSmallAsync(3, ct);
                await SkipAsync(await ReadUInt16Async(ct) * 6, ct);
                break;
            case 2: // Bell
                break;
            case 3:
                await ReadSmallAsync(3, ct);
                await ReadCutTextAsync((int)await ReadUInt32Async(ct), ct);
                break;
            case 4 or 7: // 苹果的应答和空消息，没有内容
                break;
            case 20: // 苹果的状态变化，例如空闲
                await ReadSmallAsync(1, ct);
                await SkipAsync(await ReadUInt16Async(ct), ct);
                break;
            default:
                throw new RemoteSessionException($"收到未知的 VNC 消息（类型 {type}）");
        }
    }

    async Task ReadFramebufferUpdateAsync(ZrleDecoder zrle, CancellationToken ct)
    {
        // 不等这一帧收完就请求下一帧，服务器可以趁我们接收和解码时先准备。
        // 下一次请求要等处理完这一帧才会发，所以来不及显示时最多积压一帧
        if (_mvs is null) RequestUpdate(incremental: true);
        await ReadSmallAsync(1, ct);
        int count = await ReadUInt16Async(ct);
        bool refresh = false; // 尺寸变了或画面有误，要重新取整个画面
        for (int i = 0; i < count; i++)
        {
            var header = (await ReadSmallAsync(12, ct)).Span;
            int x = BinaryPrimitives.ReadUInt16BigEndian(header), y = BinaryPrimitives.ReadUInt16BigEndian(header[2..]);
            int w = BinaryPrimitives.ReadUInt16BigEndian(header[4..]), h = BinaryPrimitives.ReadUInt16BigEndian(header[6..]);
            int encoding = BinaryPrimitives.ReadInt32BigEndian(header[8..]);

            if (encoding == EncodingExtendedDesktopSize)
            {
                refresh |= await ReadDesktopSizeAsync(status: y, w, h, ct);
                continue;
            }
            if (encoding == EncodingDesktopSize)
            {
                Framebuffer.Resize(w, h);
                refresh = true;
                continue;
            }
            if (encoding == EncodingCursor)
            {
                await ReadCursorAsync(x, y, w, h, ct);
                continue;
            }

            var region = new PixelRegion(x, y, w, h);
            CheckBounds(region);
            switch (encoding)
            {
                case EncodingRaw:
                    await ReadRawAsync(region, ct);
                    break;
                case EncodingCopyRect:
                    int sx = await ReadUInt16Async(ct), sy = await ReadUInt16Async(ct);
                    CheckBounds(region with { X = sx, Y = sy });
                    CopyRect(sx, sy, region);
                    break;
                case EncodingAppleKey when _loginKey is not null:
                    if (await ReadUInt32Async(ct) != 1) throw new RemoteSessionException("Mac 使用了不支持的加密方式");
                    _sessionKey = await ReadAsync(32, ct);
                    break;
                case EncodingZrle:
                    byte[] data = await ReadAsync(CheckLength(await ReadUInt32Async(ct), MaxMessage), ct);
                    lock (Framebuffer.Gate)
                        zrle.Decode(data, MemoryMarshal.Cast<byte, uint>(Framebuffer.Pixels.AsSpan()), Framebuffer.Width, x, y, w, h);
                    break;
                case EncodingMvs:
                    byte[] mvs = await ReadAsync(CheckLength(await ReadUInt32Async(ct), MaxMessage), ct);
                    refresh |= !DecodeMvs(mvs, region);
                    break;
                default:
                    throw new RemoteSessionException($"服务器使用了未协商的编码 {encoding}");
            }
            Framebuffer.MarkDirty(region);
        }
        Raise(new FrameUpdated());
        Volatile.Write(ref _lastUpdate, Environment.TickCount64);
        if (refresh) RequestAll();
    }

    /// <summary>
    /// 苹果没有公开这种编码，系统升级后可能变化。解不出来时返回 false，并让服务器改用其他编码；改过来之前收到的不再处理。
    /// </summary>
    bool DecodeMvs(byte[] data, PixelRegion r)
    {
        if (_mvs is null) return true;
        try
        {
            lock (Framebuffer.Gate)
                _mvs.Decode(data, MemoryMarshal.Cast<byte, uint>(Framebuffer.Pixels.AsSpan()), Framebuffer.Width, Framebuffer.Height, r.X, r.Y, r.Width, r.Height);
            return true;
        }
        catch (Exception e) when (e is RemoteSessionException or IndexOutOfRangeException or ArgumentException)
        {
            _mvs = null;
            Push(false);
            Send(SetEncodings());
            return false;
        }
    }

    /// <summary>桌面尺寸和屏幕布局。收到它也说明服务器允许改尺寸。</summary>
    async Task<bool> ReadDesktopSizeAsync(int status, int w, int h, CancellationToken ct)
    {
        int screens = (await ReadSmallAsync(4, ct)).Span[0];
        byte[] layout = await ReadAsync(screens * 16, ct);
        if (status != 0) return false; // 我们的请求被拒绝，尺寸没有变
        bool changed = (w, h) != (Framebuffer.Width, Framebuffer.Height);
        if (changed) Framebuffer.Resize(w, h);
        lock (_resizeGate)
        {
            bool first = _remoteScreen is null;
            _remoteScreen = screens == 0 ? (0, 0)
                : (BinaryPrimitives.ReadUInt32BigEndian(layout), BinaryPrimitives.ReadUInt32BigEndian(layout.AsSpan(12)));
            if (first) ApplySize();
        }
        return changed;
    }

    public override void RequestResize(int width, int height, float scale)
    {
        if (!resizeRemote || scale <= 0) return;
        lock (_resizeGate)
        {
            // VNC 不能告诉对方缩放比例，按逻辑尺寸请求，否则高分屏上远端的文字会太小
            _wantedSize = ((int)MathF.Round(width / scale), (int)MathF.Round(height / scale));
            _resizeDelay?.Cancel();
            var delay = _resizeDelay = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                await Task.Delay(ResizeDelay, delay.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                lock (_resizeGate)
                    if (!delay.IsCancellationRequested) ApplySize();
            });
        }
    }

    /// <summary>在 <see cref="_resizeGate"/> 内调用。服务器表明支持之前先记着。</summary>
    void ApplySize()
    {
        if (_remoteScreen is not var (id, flags) || _wantedSize is not var (width, height)) return;
        (width, height) = (Math.Clamp(width, MinDesktop, MaxDesktop), Math.Clamp(height, MinDesktop, MaxDesktop));
        if ((width, height) == (Framebuffer.Width, Framebuffer.Height)) return;
        var m = new byte[24];
        m[0] = 251; // SetDesktopSize，一块屏幕占满整个桌面
        m[6] = 1;
        foreach (int offset in (ReadOnlySpan<int>)[2, 16])
        {
            BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(offset), (ushort)width);
            BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(offset + 2), (ushort)height);
        }
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(8), id);
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(20), flags);
        Send(m);
    }

    async Task ReadRawAsync(PixelRegion r, CancellationToken ct)
    {
        // 按行带读取：网络等待期间不能占着画面锁
        int rowBytes = r.Width * PixelBytes;
        if (rowBytes == 0) return;
        int band = Math.Max(1, 256 * 1024 / rowBytes);
        for (int done = 0; done < r.Height;)
        {
            int rows = Math.Min(band, r.Height - done);
            byte[] data = await ReadAsync(rows * rowBytes, ct);
            lock (Framebuffer.Gate)
                for (int row = 0; row < rows; row++)
                    CopyPixels(data.AsSpan(row * rowBytes, rowBytes), Framebuffer.Pixels.AsSpan((r.Y + done + row) * Framebuffer.Stride + r.X * 4));
            done += rows;
        }
    }

    int PixelBytes => highColor ? 2 : 4;

    /// <summary>把线上格式的像素写成 B G R X。</summary>
    void CopyPixels(ReadOnlySpan<byte> source, Span<byte> target)
    {
        if (!highColor)
        {
            source.CopyTo(target);
            return;
        }
        for (int i = 0; i * 2 < source.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(target[(i * 4)..], ZrleDecoder.Expand(BinaryPrimitives.ReadUInt16LittleEndian(source[(i * 2)..])));
    }

    void CopyRect(int sx, int sy, PixelRegion r)
    {
        lock (Framebuffer.Gate)
        {
            var pixels = Framebuffer.Pixels.AsSpan();
            int stride = Framebuffer.Stride, bytes = r.Width * 4;
            // 源与目标可能重叠：向下移动时从最后一行开始
            for (int i = 0; i < r.Height; i++)
            {
                int row = sy < r.Y ? r.Height - 1 - i : i;
                pixels.Slice((sy + row) * stride + sx * 4, bytes).CopyTo(pixels[((r.Y + row) * stride + r.X * 4)..]);
            }
        }
    }

    async Task ReadCursorAsync(int hotX, int hotY, int w, int h, CancellationToken ct)
    {
        if (w > 512 || h > 512) throw new RemoteSessionException("远端光标尺寸无效");
        var pixels = new byte[w * h * 4];
        CopyPixels(await ReadAsync(w * h * PixelBytes, ct), pixels);
        int maskStride = (w + 7) / 8;
        byte[] mask = await ReadAsync(maskStride * h, ct);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var pixel = pixels.AsSpan((y * w + x) * 4, 4);
                if ((mask[y * maskStride + x / 8] & (0x80 >> (x % 8))) != 0) pixel[3] = 255;
                else pixel.Clear();
            }
        Raise(new CursorChanged(new CursorImage(w, h, hotX, hotY, pixels)));
    }

    /// <summary>负的长度表示扩展剪贴板消息。</summary>
    async Task ReadCutTextAsync(int signedLength, CancellationToken ct)
    {
        long length = Math.Abs((long)signedLength);
        if (!syncClipboard || length > MaxClipboard)
        {
            await SkipAsync(length, ct);
            return;
        }
        byte[] body = await ReadAsync((int)length, ct);
        if (signedLength >= 0)
        {
            Raise(new ClipboardReceived(DecodeLegacy(body)));
            return;
        }
        if (body.Length < 4) return;

        uint flags = BinaryPrimitives.ReadUInt32BigEndian(body);
        bool text = (flags & ExtendedClipboard.Text) != 0;
        if ((flags & ExtendedClipboard.Caps) != 0)
        {
            string? pending;
            lock (_clipboardGate) (_serverClipboard, pending) = (text ? flags : 0, _clipboardText);
            SendCutText(ExtendedClipboard.ClientCaps(), extended: true);
            if (pending is not null) SendClipboardText(pending); // 知道对方支持扩展之前交来的文本，现在按扩展方式再发
        }
        else if ((flags & ExtendedClipboard.Notify) != 0)
        {
            if (text) SendCutText(ExtendedClipboard.Header(ExtendedClipboard.Request | ExtendedClipboard.Text), extended: true);
        }
        else if ((flags & ExtendedClipboard.Provide) != 0)
        {
            if (text && ExtendedClipboard.ReadProvidedText(body, MaxClipboard) is { } received) Raise(new ClipboardReceived(received));
        }
        else if ((flags & (ExtendedClipboard.Request | ExtendedClipboard.Peek)) != 0)
        {
            string? current;
            lock (_clipboardGate) current = _clipboardText;
            if ((flags & ExtendedClipboard.Peek) != 0)
                SendCutText(ExtendedClipboard.Header(ExtendedClipboard.Notify | (current is null ? 0 : ExtendedClipboard.Text)), extended: true);
            else if (text && current is not null)
                SendCutText(ExtendedClipboard.ProvideText(current), extended: true);
        }
    }

    /// <summary>规范要求 Latin-1，但不少服务器直接发 UTF-8；能按 UTF-8 严格解码的就当 UTF-8。</summary>
    static string DecodeLegacy(byte[] data)
    {
        try { return StrictUtf8.GetString(data); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(data); }
    }

    void CheckBounds(PixelRegion r)
    {
        if (r.X + r.Width > Framebuffer.Width || r.Y + r.Height > Framebuffer.Height)
            throw new RemoteSessionException("服务器发来的画面区域越界");
    }

    // ---------------------------------------------------------------- 发送

    async Task WriteLoopAsync(Stream output, CancellationToken ct)
    {
        await foreach (byte[] message in _outgoing.Reader.ReadAllAsync(ct)) await output.WriteAsync(message, ct);
    }

    void Send(byte[] message)
    {
        if (_ready) _outgoing.Writer.TryWrite(message);
    }

    /// <summary>重新取整个画面。</summary>
    void RequestAll()
    {
        RequestUpdate(incremental: false);
        if (_mvs is not null) Push(true);
    }

    /// <summary>
    /// 苹果的扩展消息：让服务器有变化就主动发，不用逐帧请求。自适应编码只有这样才会补上细节，逐帧请求时画面一直偏软。
    /// </summary>
    void Push(bool enabled)
    {
        var m = new byte[16];
        m[0] = 9;
        m[3] = enabled ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(12), (ushort)Framebuffer.Width);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(14), (ushort)Framebuffer.Height);
        Send(m);
    }

    /// <summary>锁屏等情况下服务器可能停止主动发送，所以安静一段时间就重新要一次。</summary>
    async Task KeepPushingAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PushTimeout);
        while (_mvs is not null && await timer.WaitForNextTickAsync(ct))
        {
            if (_mvs is null || Environment.TickCount64 - Volatile.Read(ref _lastUpdate) < PushTimeout.TotalMilliseconds) continue;
            RequestUpdate(incremental: true);
            Push(true);
        }
    }

    void RequestUpdate(bool incremental)
    {
        var m = new byte[10];
        m[0] = 3;
        m[1] = incremental ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(6), (ushort)Framebuffer.Width);
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(8), (ushort)Framebuffer.Height);
        Send(m);
    }

    public override void SendPointer(int x, int y, RemoteButtons buttons)
    {
        // RFB 的位序是左、中、右，与常见的左、右、中不同
        _buttons = (byte)((buttons.HasFlag(RemoteButtons.Left) ? 1 : 0)
            | (buttons.HasFlag(RemoteButtons.Middle) ? 2 : 0)
            | (buttons.HasFlag(RemoteButtons.Right) ? 4 : 0));
        SendPointerMessage(x, y, _buttons);
    }

    public override void SendWheel(int x, int y, int horizontal, int vertical)
    {
        // RFB 把滚轮表示成按钮 4-7 的点击，不足一格的先攒着
        _wheelX += horizontal;
        _wheelY += vertical;
        for (; Math.Abs(_wheelY) >= WheelNotch; _wheelY -= Math.Sign(_wheelY) * WheelNotch) Click(_wheelY > 0 ? 8 : 16);
        for (; Math.Abs(_wheelX) >= WheelNotch; _wheelX -= Math.Sign(_wheelX) * WheelNotch) Click(_wheelX > 0 ? 64 : 32);

        void Click(int button)
        {
            SendPointerMessage(x, y, (byte)(_buttons | button));
            SendPointerMessage(x, y, _buttons);
        }
    }

    void SendPointerMessage(int x, int y, byte mask)
    {
        var m = new byte[6];
        m[0] = 5;
        m[1] = mask;
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(2), (ushort)Math.Clamp(x, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(4), (ushort)Math.Clamp(y, 0, ushort.MaxValue));
        Send(m);
    }

    public override void SendKey(KeyInput key)
    {
        if (Keysyms.Find(key) is not { } keysym) return;
        var m = new byte[8];
        m[0] = 4;
        m[1] = key.Down ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(4), keysym);
        Send(m);
    }

    public override bool SyncsClipboardText => syncClipboard;

    /// <summary>对方不支持扩展剪贴板时只能发 Latin-1，含其他文字（如中文）的内容会被忽略。</summary>
    public override void SendClipboardText(string text)
    {
        if (!syncClipboard || text.Length > MaxClipboard / 4) return; // UTF-8 最多每个字符 3 字节，再加换行转换
        uint server;
        lock (_clipboardGate) (_clipboardText, server) = (text, _serverClipboard);
        if ((server & ExtendedClipboard.Notify) != 0)
            SendCutText(ExtendedClipboard.Header(ExtendedClipboard.Notify | ExtendedClipboard.Text), extended: true);
        else if (server != 0)
            SendCutText(ExtendedClipboard.ProvideText(text), extended: true);
        else if (text.All(c => c <= 0xff))
            SendCutText(Encoding.Latin1.GetBytes(text.ReplaceLineEndings("\n")), extended: false);
    }

    void SendCutText(byte[] body, bool extended)
    {
        var m = new byte[8 + body.Length];
        m[0] = 6;
        BinaryPrimitives.WriteInt32BigEndian(m.AsSpan(4), extended ? -body.Length : body.Length);
        body.CopyTo(m, 8);
        Send(m);
    }

    // ---------------------------------------------------------------- 读取辅助

    async Task<byte[]> ReadAsync(int count, CancellationToken ct)
    {
        var data = new byte[count];
        await _stream.ReadExactlyAsync(data, ct);
        return data;
    }

    async ValueTask<ReadOnlyMemory<byte>> ReadSmallAsync(int count, CancellationToken ct)
    {
        await _stream.ReadExactlyAsync(_small.AsMemory(0, count), ct);
        return _small.AsMemory(0, count);
    }

    async ValueTask<int> ReadUInt16Async(CancellationToken ct) =>
        BinaryPrimitives.ReadUInt16BigEndian((await ReadSmallAsync(2, ct)).Span);

    async ValueTask<uint> ReadUInt32Async(CancellationToken ct) =>
        BinaryPrimitives.ReadUInt32BigEndian((await ReadSmallAsync(4, ct)).Span);

    async Task<string> ReadTextAsync(CancellationToken ct) =>
        Encoding.UTF8.GetString(await ReadAsync(CheckLength(await ReadUInt32Async(ct), MaxText), ct));

    async Task SkipAsync(long count, CancellationToken ct)
    {
        var scratch = new byte[(int)Math.Min(count, 8192)];
        while (count > 0)
        {
            int n = (int)Math.Min(count, scratch.Length);
            await _stream.ReadExactlyAsync(scratch.AsMemory(0, n), ct);
            count -= n;
        }
    }

    static int CheckLength(uint length, int max) =>
        length <= max ? (int)length : throw new RemoteSessionException("服务器发来的数据过大");
}
