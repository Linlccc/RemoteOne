using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Devolutions.IronRdp;
using IronPixelFormat = Devolutions.IronRdp.PixelFormat;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// RDP 客户端，协议由 IronRDP 处理。没有用它自带的 <c>Connection.Connect</c>，因为那个函数会接受任何服务器证书；
/// 这里在发送凭据之前先核对证书。
/// </summary>
public sealed class RdpSession(
    string host, int port, Credentials credentials, int width, int height,
    CertificateTrustStore trustStore, Func<CertificatePrompt, Task<bool>> confirmCertificate, bool playAudio, RdpClipboard? clipboard = null) : RemoteSession(PixelOrder.Rgba)
{
    static readonly TimeSpan ResizeDelay = TimeSpan.FromMilliseconds(400), ClipboardTimeoutInterval = TimeSpan.FromSeconds(5);

    readonly DirectDvcEventQueue _displayEvents = DirectDvcEventQueue.New(64);
    (uint ChannelId, ulong EndpointId, long MaxArea)? _displayChannel;
    DisplayLayout? _wantedLayout;
    DisplayLayout _appliedLayout = DisplayLayout.Create(width, height, scale: 1);
    readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    readonly SemaphoreSlim _writeLock = new(1, 1);
    readonly Lock _stageLock = new(), _inputLock = new();
    readonly InputDatabase _input = InputDatabase.New();
    volatile bool _ready;
    ActiveStage? _stage;
    DecodedImage? _image;
    RemoteButtons _buttons;
    CancellationTokenSource? _resizeDelay;

    protected override async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        try { await RunSessionAsync(cancellationToken); }
        catch (IronRdpException e)
        {
            throw new RemoteSessionException(e.Inner?.Kind is IronRdpErrorKind.CredsspError or IronRdpErrorKind.AccessDenied
                ? "登录失败，请检查用户名、密码和域" : "RDP 错误：" + e.Message, e);
        }
        catch (ServerRedirectionException e) { throw new RemoteSessionException("服务器要求重定向到另一台主机，暂不支持", e); }
        catch (IronRdpLibException e)
        {
            // IronRDP 把对端断开也包成自己的异常
            throw new RemoteSessionException("RDP 连接中断：" + e.Message, e);
        }
        catch (System.Security.Authentication.AuthenticationException e) { throw new RemoteSessionException("TLS 握手失败：" + e.Message, e); }
    }

    async Task RunSessionAsync(CancellationToken ct)
    {
        using var client = await ConnectTcpAsync(host, port, ct);
        using var closeOnCancel = ct.Register(client.Dispose);
        var (result, framed) = await ConnectAsync(client, ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task writer = Task.CompletedTask, clipboardPump = Task.CompletedTask;
        try
        {
            ResetImage(result.DesktopSize);
            _stage = ActiveStage.New(result);
            _ready = true;
            Raise(new SessionConnected(host));
            writer = WriteLoopAsync(framed, stop.Token);
            if (clipboard is not null) clipboardPump = ClipboardLoopAsync(clipboard, stop.Token);
            var reader = ReadLoopAsync(framed, stop.Token);
            await await Task.WhenAny(reader, writer);
        }
        finally
        {
            _ready = false;
            await stop.CancelAsync();
            await Task.WhenAll(writer, clipboardPump).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (_stageLock)
            {
                _stage?.Dispose();
                _image?.Dispose();
                _stage = null;
                _image = null;
                _displayEvents.Dispose();
            }
            framed.GetInner().Item1.Dispose();
        }
    }

    // ---------------------------------------------------------------- 连接

    async Task<(ConnectionResult, Framed<SslStream>)> ConnectAsync(TcpClient client, CancellationToken ct)
    {
        var connector = ClientConnector.New(BuildConfig(), client.Client.LocalEndPoint!.ToString()!);
        connector.WithDynamicChannelDirect(DisplayChannelConfig());
        if (clipboard is not null) connector.AttachStaticCliprdr(clipboard.BuildChannel());
        if (playAudio)
        {
            // 只播放，不启用麦克风。通道由连接持有，会话释放时停止播放
            using var audio = NativeAudio.New(playback: true, capture: false, "", "", 0);
            connector.WithNativeAudio(audio);
        }
        using var buffer = WriteBuf.New();

        SslStream tls;
        X509Certificate2 certificate;
        SslPolicyErrors errors = SslPolicyErrors.None;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                var plain = new Framed<NetworkStream>(client.GetStream());
                while (!connector.ShouldPerformSecurityUpgrade())
                    await Connection.SingleSequenceStep(connector, buffer, plain, timeout.Token);

                // 回调只记录结果；真正的信任判断在下面，那时还没有发送任何凭据
                tls = new SslStream(client.GetStream(), false, (_, _, _, e) => { errors = e; return true; });
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host, AllowTlsResume = false }, timeout.Token);
                certificate = new X509Certificate2(tls.RemoteCertificate ?? throw new RemoteSessionException("服务器没有提供证书"));
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new RemoteSessionException("RDP 握手超时，对方可能不是 RDP 服务", e);
            }
        }

        using (certificate)
        {
            if (errors != SslPolicyErrors.None) await VerifyFingerprintAsync(certificate);
            connector.MarkSecurityUpgradeAsDone();
            var framed = new Framed<SslStream>(tls);
            if (connector.ShouldPerformCredssp()) await AuthenticateAsync(connector, framed, certificate.GetPublicKey(), buffer, ct);

            while (!connector.DynState.IsTerminal())
                await Connection.SingleSequenceStep(connector, buffer, framed, ct);
            using var state = connector.ConsumeAndCastToClientConnectorState();
            return state.EnumType switch
            {
                ClientConnectorStateType.Connected => (state.GetConnectedResult(), framed),
                ClientConnectorStateType.Redirected => throw new RemoteSessionException("服务器要求重定向到另一台主机，暂不支持"),
                _ => throw new RemoteSessionException("RDP 连接失败"),
            };
        }
    }

    DirectDvcConfig DisplayChannelConfig()
    {
        var config = DirectDvcConfig.New(_displayEvents.Sink);
        config.AddChannel(DisplayLayout.ChannelName);
        return config;
    }

    Config BuildConfig()
    {
        var builder = ConfigBuilder.New();
        builder.WithUsernameAndPassword(credentials.Username, credentials.Password);
        if (credentials.Domain.Length > 0) builder.Domain = credentials.Domain;
        builder.SetDesktopSize((ushort)_appliedLayout.Height, (ushort)_appliedLayout.Width);
        // 同时声明 TLS 和 NLA：支持 NLA 的服务器仍会选 NLA，xrdp 只支持 TLS
        builder.EnableTls = true;
        builder.EnableCredssp = true;
        builder.Autologon = true; // 没有 NLA 时也直接用填好的密码登录，不用在远端再输一遍
        builder.ClientName = "RemoteOne";
        builder.ClientDir = "C:\\";
        builder.PerformanceFlags = PerformanceFlags.NewDefault();
        builder.EnableServerPointer = true;
        builder.PointerSoftwareRendering = false;
        return builder.Build();
    }

    async Task VerifyFingerprintAsync(X509Certificate2 certificate)
    {
        string endpoint = $"{host.ToLowerInvariant()}:{port}";
        string fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        string? known = trustStore.Find(endpoint);
        if (known == fingerprint) return;
        if (!await confirmCertificate(new(endpoint, certificate.Subject, fingerprint, Changed: known is not null)))
            throw new RemoteSessionException("未信任服务器证书，已取消连接");
        trustStore.Trust(endpoint, fingerprint);
    }

    /// <summary>网络级身份验证（CredSSP + NTLM）。</summary>
    async Task AuthenticateAsync(ClientConnector connector, Framed<SslStream> framed, byte[] publicKey, WriteBuf buffer, CancellationToken ct)
    {
        var init = CredsspSequence.Init(connector, host, publicKey, CredsspPackage.Ntlm, null);
        var sequence = init.GetCredsspSequence();
        var request = init.GetTsRequest();
        while (true)
        {
            ClientState state;
            using (var generator = sequence.ProcessTsRequest(request))
            {
                var step = generator.Start();
                // NTLM 不需要联系域控制器，所以不会挂起等待网络请求
                if (!step.IsCompleted()) throw new RemoteSessionException("服务器要求 Kerberos 认证，暂不支持");
                state = step.ClientStateIfCompleted;
            }

            buffer.Clear();
            var written = sequence.HandleProcessResult(state, buffer);
            if (written.Size.IsSome())
            {
                var response = new byte[(int)written.Size.Get()];
                buffer.ReadIntoBuf(response);
                await framed.Write(response);
            }

            if (sequence.NextPduHint() is not { } hint) return;
            if (sequence.DecodeServerMessage(await framed.ReadByHint(hint, ct)) is not { } next) return;
            request = next;
        }
    }

    // ---------------------------------------------------------------- 接收

    async Task ReadLoopAsync(Framed<SslStream> framed, CancellationToken ct)
    {
        while (true)
        {
            var (action, payload) = await framed.ReadPdu(ct);
            ActiveStageOutputIterator outputs;
            lock (_stageLock)
            {
                outputs = _stage!.Process(_image!, action, payload);
                ReadDisplayEvents();
            }
            using (outputs)
                if (!await HandleOutputsAsync(outputs, framed, ct)) return;
        }
    }

    async Task<bool> HandleOutputsAsync(ActiveStageOutputIterator outputs, Framed<SslStream> framed, CancellationToken ct)
    {
        bool painted = false;
        while (!outputs.IsEmpty())
        {
            using var output = outputs.Next()!;
            switch (output.EnumType)
            {
                case ActiveStageOutputType.Terminate:
                    return false;
                case ActiveStageOutputType.ResponseFrame:
                    using (var frame = output.ResponseFrame) _outgoing.Writer.TryWrite(ToBytes(frame));
                    break;
                case ActiveStageOutputType.GraphicsUpdate:
                    CopyFromImage(output.GraphicsUpdate);
                    painted = true;
                    break;
                case ActiveStageOutputType.PointerDefault:
                    Raise(new CursorChanged(null));
                    break;
                case ActiveStageOutputType.PointerHidden:
                    Raise(new CursorChanged(new CursorImage(0, 0, 0, 0, [])));
                    break;
                case ActiveStageOutputType.PointerBitmap:
                    using (var pointer = output.PointerBitmap) Raise(new CursorChanged(ToCursor(pointer)));
                    break;
                case ActiveStageOutputType.DeactivateAll:
                    await ReactivateAsync(framed, ct);
                    painted = true;
                    break;
            }
        }
        if (painted) Raise(new FrameUpdated());
        return true;
    }

    void CopyFromImage(InclusiveRectangle damage)
    {
        lock (_stageLock)
            lock (Framebuffer.Gate)
            {
                _image!.CopyRectInto(damage, Framebuffer.Pixels, (nuint)Framebuffer.Stride);
                Framebuffer.MarkDirty(new(damage.Left, damage.Top, damage.Right - damage.Left + 1, damage.Bottom - damage.Top + 1));
            }
    }

    /// <summary>服务器改变桌面尺寸时会停用会话，再走一遍激活流程。期间独占连接，不能插入输入。</summary>
    async Task ReactivateAsync(Framed<SslStream> framed, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            ConnectionActivationSequence sequence;
            lock (_stageLock) sequence = _stage!.CreateConnectionActivation();
            using var buffer = WriteBuf.New();
            while (sequence.State.Type != ConnectionActivationStateType.Finalized)
                await Connection.SingleSequenceStep(sequence, buffer, framed, ct);

            var final = sequence.State.Finalized;
            ResetImage(final.DesktopSize);
            lock (_stageLock)
            {
                _stage!.Reactivate(sequence.IoChannelId, sequence.UserChannelId, final.ShareId, final.EnableServerPointer,
                    final.PointerSoftwareRendering, final.StaticChannelChunkSize, final.WindowSupportLevel);
                _stage.EnableServerPointer = final.EnableServerPointer;
            }
        }
        finally { _writeLock.Release(); }
    }

    void ResetImage(DesktopSize size)
    {
        lock (_stageLock)
        {
            _image?.Dispose();
            _image = DecodedImage.New(IronPixelFormat.RgbA32, size.Width, size.Height);
            Framebuffer.Resize(size.Width, size.Height);
        }
    }

    static CursorImage ToCursor(DecodedPointer pointer)
    {
        using var data = pointer.Data;
        byte[] pixels = ToBytes(data);
        // IronRDP 给的是未预乘的 RGBA，转成预乘的 BGRA
        for (int i = 0; i + 3 < pixels.Length; i += 4)
        {
            int a = pixels[i + 3];
            (pixels[i], pixels[i + 1], pixels[i + 2]) =
                ((byte)(pixels[i + 2] * a / 255), (byte)(pixels[i + 1] * a / 255), (byte)(pixels[i] * a / 255));
        }
        return new(pointer.Width, pointer.Height, pointer.HotspotX, pointer.HotspotY, pixels);
    }

    static byte[] ToBytes(VecU8 data)
    {
        var bytes = new byte[(int)data.Size];
        data.Fill(bytes);
        return bytes;
    }

    // ---------------------------------------------------------------- 剪贴板

    async Task ClipboardLoopAsync(RdpClipboard source, CancellationToken ct)
    {
        var timeouts = new PeriodicTimer(ClipboardTimeoutInterval);
        using (timeouts)
        {
            var tick = timeouts.WaitForNextTickAsync(ct).AsTask();
            var next = source.Messages.WaitToReadAsync(ct).AsTask();
            while (true)
            {
                await await Task.WhenAny(tick, next);
                if (tick.IsCompleted)
                {
                    Submit(stage => stage.DriveClipboardTimeouts());
                    tick = timeouts.WaitForNextTickAsync(ct).AsTask();
                }
                if (next.IsCompleted)
                {
                    while (source.Messages.TryRead(out var message))
                        using (message)
                            Submit(stage => stage.SubmitClipboardMessage(message));
                    next = source.Messages.WaitToReadAsync(ct).AsTask();
                }
            }
        }

        void Submit(Func<ActiveStage, VecU8> encode)
        {
            try
            {
                lock (_stageLock)
                {
                    using var frame = encode(_stage!);
                    if (frame.Size > 0) _outgoing.Writer.TryWrite(ToBytes(frame));
                }
            }
            catch (IronRdpException) { } // 只是这一次复制或粘贴失败（例如服务器禁用了剪贴板），会话继续
        }
    }

    // ---------------------------------------------------------------- 发送

    async Task WriteLoopAsync(Framed<SslStream> framed, CancellationToken ct)
    {
        await foreach (byte[] message in _outgoing.Reader.ReadAllAsync(ct))
        {
            await _writeLock.WaitAsync(ct);
            try { await framed.Write(message); }
            finally { _writeLock.Release(); }
        }
    }

    void Send(Operation operation)
    {
        if (!_ready) return;
        lock (_inputLock)
        {
            using var frame = _input.Apply(operation).Encode();
            // 状态没有变化时没有事件可发（例如重复的同一位置）
            if (frame.Size > 0) _outgoing.Writer.TryWrite(ToBytes(frame));
        }
    }

    public override void SendPointer(int x, int y, RemoteButtons buttons)
    {
        Move(x, y);
        var changed = buttons ^ _buttons;
        _buttons = buttons;
        foreach (var (flag, type) in ButtonMap)
        {
            if (!changed.HasFlag(flag)) continue;
            var button = MouseButton.New(type);
            Send(buttons.HasFlag(flag) ? button.AsOperationMouseButtonPressed() : button.AsOperationMouseButtonReleased());
        }
    }

    static readonly (RemoteButtons, MouseButtonType)[] ButtonMap =
    [
        (RemoteButtons.Left, MouseButtonType.Left), (RemoteButtons.Right, MouseButtonType.Right),
        (RemoteButtons.Middle, MouseButtonType.Middle), (RemoteButtons.X1, MouseButtonType.X1), (RemoteButtons.X2, MouseButtonType.X2),
    ];

    void Move(int x, int y) =>
        Send(MousePosition.New((ushort)Math.Clamp(x, 0, ushort.MaxValue), (ushort)Math.Clamp(y, 0, ushort.MaxValue)).AsMoveOperation());

    public override void SendWheel(int x, int y, int horizontal, int vertical)
    {
        Move(x, y);
        Rotate(true, vertical);
        Rotate(false, horizontal);

        // 协议里滚动量只有 9 位有符号数，大的要拆开
        void Rotate(bool isVertical, int units)
        {
            while (units != 0)
            {
                int part = Math.Clamp(units, -240, 240);
                Send(WheelRotations.New(isVertical, (short)part).AsOperation());
                units -= part;
            }
        }
    }

    public override void SendKey(KeyInput key)
    {
        if (Scancodes.Find(key.Code) is not { } value) return;
        var scancode = Scancode.FromU16(value);
        Send(key.Down ? scancode.AsOperationKeyPressed() : scancode.AsOperationKeyReleased());
    }

    public override void RequestResize(int width, int height, float scale)
    {
        // 拖动窗口时尺寸连续变化，停下来再发
        _resizeDelay?.Cancel();
        var delay = _resizeDelay = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            await Task.Delay(ResizeDelay, delay.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (delay.IsCancellationRequested) return;
            lock (_stageLock)
            {
                _wantedLayout = DisplayLayout.Create(width, height, scale);
                ApplyLayout();
            }
        });
    }

    // ---------------------------------------------------------------- 显示控制通道，以下都在 _stageLock 内调用

    void ReadDisplayEvents()
    {
        while (_displayEvents.NextEvent() is { } e)
        {
            using (e)
            {
                switch (e.Kind)
                {
                    case DirectDvcEventKind.Data:
                        using (var data = e.TakeData())
                            if (DisplayLayout.ReadMaxArea(ToBytes(data)) is { } maxArea) _displayChannel = (e.ChannelId, e.EndpointId, maxArea);
                        ApplyLayout();
                        break;
                    case DirectDvcEventKind.Closed:
                        _displayChannel = null;
                        break;
                }
            }
        }
    }

    /// <summary>把想要的尺寸发给服务器。服务器声明能力之前先记着；不支持这个通道的服务器保持连接时的尺寸。</summary>
    void ApplyLayout()
    {
        if (_stage is null || _displayChannel is not var (channelId, endpointId, maxArea) || _wantedLayout is not { } wanted) return;
        var layout = wanted.FitArea(maxArea);
        if (layout == _appliedLayout) return;
        try
        {
            using var frame = _stage.SendDirectDvcData(channelId, endpointId, layout.Encode());
            _outgoing.Writer.TryWrite(ToBytes(frame));
            _appliedLayout = layout;
        }
        catch (IronRdpException) { } // 通道刚好关闭，保持原尺寸即可
    }
}
