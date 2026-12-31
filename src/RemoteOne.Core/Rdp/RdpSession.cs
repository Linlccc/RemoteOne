using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Devolutions.IronRdp;
using IronPixelFormat = Devolutions.IronRdp.PixelFormat;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// RDP 客户端，协议由 IronRDP 处理。没有用它自带的 <c>Connection.Connect</c>，因为那个函数会接受任何服务器证书；
/// 这里在发送凭据之前先核对证书。
/// </summary>
public sealed class RdpSession(
    ConnectionProfile profile, Credentials credentials, int width, int height,
    ServerIdentity identity, RdpClipboard? clipboard = null) : DesktopSession(PixelOrder.Rgba)
{
    const string ServerDisconnected = "disconnect provider ultimatum";
    const string EndedByServer = "initiated by an administrative tool on the server";
    const int MaxRedirections = 5;

    static readonly TimeSpan ResizeDelay = TimeSpan.FromMilliseconds(400), ClipboardTimeoutInterval = TimeSpan.FromSeconds(5);

    readonly bool _fixedSize = profile is { DesktopWidth: > 0, DesktopHeight: > 0 };
    DirectDvcEventQueue _channelEvents = null!; // 每次连接新建
    (uint ChannelId, ulong EndpointId, long MaxArea)? _displayChannel;
    DisplayLayout? _wantedLayout;
    DisplayLayout _appliedLayout = profile is { DesktopWidth: > 0, DesktopHeight: > 0 }
        ? DisplayLayout.Create(profile.DesktopWidth, profile.DesktopHeight, scale: 1)
        : DisplayLayout.Create(width, height, scale: 1);
    readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    readonly SemaphoreSlim _writeLock = new(1, 1);
    readonly Lock _stageLock = new(), _inputLock = new();
    ushort _userChannel;
    ushort? _clipboardChannel;
    bool _clipboardStarted;
    readonly InputDatabase _input = InputDatabase.New();
    volatile bool _ready;
    ActiveStage? _stage;
    DecodedImage? _image;
    RemoteButtons _buttons;
    CancellationTokenSource? _resizeDelay;
    bool _connected, _wantsGraphics; // 服务器只肯用图形管线传画面时才用它
    GraphicsPipeline? _graphics;
    readonly List<byte[]> _graphicsReplies = [];
    (uint ChannelId, ulong EndpointId) _graphicsChannel;

    /// <summary>服务器让我们重新连接时给的信息：GNOME 的“远程登录”在登录前后由不同的进程接待。</summary>
    sealed record Redirection(byte[] Token, Credentials Credentials);

    sealed class RedirectedException(Redirection target) : Exception
    {
        public Redirection Target => target;
    }

    protected override async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            Redirection? redirection = null;
            for (int redirections = 0; ;)
            {
                try
                {
                    await RunSessionAsync(redirection, cancellationToken);
                    return;
                }
                catch (IronRdpException e) when (!_wantsGraphics && !_connected && e.Message.Contains(ServerDisconnected))
                {
                    // GNOME 的远程桌面在客户端没有声明图形管线时直接断开，不说原因。声明后再连一次
                    _wantsGraphics = true;
                }
                catch (RedirectedException e) when (++redirections <= MaxRedirections) { redirection = e.Target; }
            }
        }
        catch (RedirectedException e) { throw new RemoteSessionException("服务器一直要求重新连接，已停止", e); }
        catch (IronRdpException e) when (e.Message.Contains(EndedByServer))
        {
            // GNOME 在客户端连上之后才申请共享桌面，锁屏时会被拒绝；中途锁屏也会断开
            throw new RemoteSessionException(_wantsGraphics
                ? "对方拒绝共享桌面。GNOME 桌面（如 Ubuntu）锁屏时不能远程连接，请先在那台电脑上解锁屏幕" : "对方的管理员断开了这次连接", e);
        }
        catch (IronRdpException e) when (e.Message.Contains(ServerDisconnected))
        {
            throw new RemoteSessionException("服务器断开了连接，没有说明原因", e);
        }
        catch (IronRdpException e)
        {
            throw new RemoteSessionException(e.Inner?.Kind is IronRdpErrorKind.CredsspError or IronRdpErrorKind.AccessDenied
                ? "登录失败，请检查用户名、密码和域" : "RDP 错误：" + e.Message, e);
        }
        catch (IronRdpLibException e)
        {
            // IronRDP 把对端断开也包成自己的异常
            throw new RemoteSessionException("RDP 连接中断：" + e.Message, e) { IsNetworkFailure = true };
        }
    }

    async Task RunSessionAsync(Redirection? redirection, CancellationToken ct)
    {
        // 重新连接时不能留着上一次的状态
        _channelEvents = DirectDvcEventQueue.New(64);
        _graphics = _wantsGraphics ? new(Framebuffer) : null;
        _graphicsReplies.Clear();
        (_displayChannel, _clipboardChannel, _clipboardStarted) = (null, null, false);
        while (_outgoing.Reader.TryRead(out _)) { }

        using var client = await ConnectTcpAsync(profile.Host, profile.Port, ct);
        using var closeOnCancel = ct.Register(client.Dispose);
        var (result, framed) = await ConnectAsync(client, redirection, ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task writer = Task.CompletedTask, clipboardPump = Task.CompletedTask;
        try
        {
            ResetImage(result.DesktopSize);
            _userChannel = result.UserChannelId;
            _stage = ActiveStage.New(result);
            _ready = _connected = true;
            Raise(new SessionConnected(profile.Host));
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
                _channelEvents.Dispose();
            }
            framed.GetInner().Item1.Dispose();
        }
    }

    // ---------------------------------------------------------------- 连接

    async Task<(ConnectionResult, Framed<SslStream>)> ConnectAsync(TcpClient client, Redirection? redirection, CancellationToken ct)
    {
        var login = redirection?.Credentials ?? credentials;
        var connector = ClientConnector.New(BuildConfig(login), client.Client.LocalEndPoint!.ToString()!);
        connector.WithDynamicChannelDirect(DisplayChannelConfig());
        if (clipboard is not null) connector.AttachStaticCliprdr(clipboard.BuildChannel());
        if (profile.PlayAudio || profile.UseMicrophone)
        {
            // 通道由连接持有，会话释放时停止播放和录音
            using var audio = NativeAudio.New(playback: profile.PlayAudio, capture: profile.UseMicrophone, "", "", 0);
            connector.WithNativeAudio(audio);
        }
        using var buffer = WriteBuf.New();

        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                var plain = new Framed<NetworkStream>(client.GetStream());
                bool first = true;
                while (!connector.ShouldPerformSecurityUpgrade())
                {
                    if (await StepAsync(connector, buffer, plain, timeout.Token) is not { } message) continue;
                    if (first && redirection is not null) message = ConnectRequest.WithRoutingToken(message, redirection.Token);
                    first = false;
                    await plain.Write(message);
                }
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new RemoteSessionException("RDP 握手超时，对方可能不是 RDP 服务", e);
            }
        }

        var (tls, publicKey) = await identity.AuthenticateAsync(client.GetStream(), profile.Host, profile.Port, ConnectTimeout, ct);
        connector.MarkSecurityUpgradeAsDone();
        var framed = new Framed<SslStream>(tls);
        if (connector.ShouldPerformCredssp()) await AuthenticateAsync(connector, framed, publicKey, buffer, ct);

        bool declared = _graphics is null;
        while (!connector.DynState.IsTerminal())
        {
            if (await StepAsync(connector, buffer, framed, ct) is not { } message) continue;
            if (!declared) declared = ConnectRequest.AddGraphicsPipeline(message);
            await framed.Write(message);
        }
        using var state = connector.ConsumeAndCastToClientConnectorState();
        return state.EnumType switch
        {
            ClientConnectorStateType.Connected => (state.GetConnectedResult(), framed),
            ClientConnectorStateType.Redirected => throw Redirect(state.GetRedirectedResult()),
            _ => throw new RemoteSessionException("RDP 连接失败"),
        };
    }

    /// <summary>和 <c>Connection.SingleSequenceStep</c> 一样走一步，但要发的报文交给调用方。</summary>
    static async Task<byte[]?> StepAsync<T>(ClientConnector connector, WriteBuf buffer, Framed<T> framed, CancellationToken ct) where T : Stream
    {
        buffer.Clear();
        var written = connector.NextPduHint() is { } hint
            ? connector.Step(await framed.ReadByHint(hint, ct), buffer)
            : connector.StepNoInput(buffer);
        if (written.WrittenType == WrittenType.Nothing) return null;
        var message = new byte[written.Size.Get()];
        buffer.ReadIntoBuf(message);
        return message;
    }

    /// <summary>只接受“回到同一台服务器”的重定向：带着标记重新连，用它给的一次性账号登录。</summary>
    static Exception Redirect(ServerRedirection redirection)
    {
        using VecU8 token = redirection.LoadBalanceInfo, secret = redirection.Password;
        if (token.Size == 0 || redirection.GetUsername() is not { Length: > 0 } user || redirection.GetTargetNetAddress().Length > 0 || redirection.GetTargetFqdn().Length > 0)
            return new RemoteSessionException("服务器要求重定向到另一台主机，暂不支持");
        string password = Encoding.Unicode.GetString(ToBytes(secret)).TrimEnd('\0');
        return new RedirectedException(new(ToBytes(token), new Credentials(user, password, redirection.GetDomain())));
    }

    DirectDvcConfig DisplayChannelConfig()
    {
        var config = DirectDvcConfig.New(_channelEvents.Sink);
        config.AddChannel(DisplayLayout.ChannelName);
        if (_graphics is not null) config.AddChannel(GraphicsPipeline.ChannelName);
        return config;
    }

    Config BuildConfig(Credentials login)
    {
        var builder = ConfigBuilder.New();
        builder.WithUsernameAndPassword(login.Username, login.Password);
        if (login.Domain.Length > 0) builder.Domain = login.Domain;
        builder.SetDesktopSize((ushort)_appliedLayout.Height, (ushort)_appliedLayout.Width);
        // 同时声明 TLS 和 NLA：支持 NLA 的服务器仍会选 NLA，xrdp 只支持 TLS
        builder.EnableTls = true;
        builder.EnableCredssp = true;
        builder.Autologon = true; // 没有 NLA 时也直接用填好的密码登录，不用在远端再输一遍
        builder.ClientName = "RemoteOne";
        builder.ClientDir = "C:\\";
        builder.PerformanceFlags = profile.LowBandwidth ? PlainDesktop() : PerformanceFlags.NewDefault();
        builder.EnableServerPointer = true;
        builder.PointerSoftwareRendering = false;
        return builder.Build();
    }

    static PerformanceFlags PlainDesktop()
    {
        var flags = PerformanceFlags.NewEmpty();
        foreach (var flag in (ReadOnlySpan<PerformanceFlagsType>)
            [PerformanceFlagsType.DisableWallpaper, PerformanceFlagsType.DisableFullWindowDrag, PerformanceFlagsType.DisableMenuAnimations, PerformanceFlagsType.DisableTheming])
            flags.AddFlag(flag);
        return flags;
    }

    /// <summary>网络级身份验证（CredSSP）。填了域控制器时先用 Kerberos，否则用 NTLM。</summary>
    async Task AuthenticateAsync(ClientConnector connector, Framed<SslStream> framed, byte[] publicKey, WriteBuf buffer, CancellationToken ct)
    {
        var kdc = profile.KerberosKdc.Length > 0 ? KerberosClient.ParseAddress(profile.KerberosKdc) : null;
        var init = CredsspSequence.Init(connector, profile.Host, publicKey,
            kdc is null ? CredsspPackage.Ntlm : CredsspPackage.Negotiate, kdc is null ? null : KerberosConfig.NewWithKdcUrl(kdc.ToString()));
        var sequence = init.GetCredsspSequence();
        var request = init.GetTsRequest();
        while (true)
        {
            ClientState state;
            using (var generator = sequence.ProcessTsRequest(request))
            {
                var step = generator.Start();
                while (step.IsSuspended())
                {
                    if (kdc is null) throw new RemoteSessionException("服务器要求 Kerberos 登录，请填写域控制器地址");
                    using var data = step.NetworkRequestIfSuspended!.Data;
                    step = generator.Resume(await KerberosClient.SendAsync(kdc, ToBytes(data), ct));
                }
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
            bool painted;
            _clipboardChannel ??= ClipboardHandshake.ChannelOf(payload);
            lock (_stageLock)
            {
                outputs = _stage!.Process(_image!, action, payload);
                painted = ReadChannelEvents();
            }
            if (painted) Raise(new FrameUpdated());
            using (outputs)
                if (!await HandleOutputsAsync(outputs, framed, ct)) return;
            SendGraphicsReplies();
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
                case ActiveStageOutputType.ServerRedirection:
                    throw Redirect(output.ServerRedirection);
                case ActiveStageOutputType.GraphicsUpdate when _graphics is { IsActive: true }:
                    break; // 画面由图形管线负责，尺寸也可能不一样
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
                            await HandleAsync(message);
                    next = source.Messages.WaitToReadAsync(ct).AsTask();
                }
            }
        }

        async Task HandleAsync(ClipboardMessage message)
        {
            bool offersFiles = message.MessageType == ClipboardMessageType.SendInitiateFileCopy;
            if (offersFiles && !_clipboardStarted)
            {
                if (_clipboardChannel is not { } channel) return;
                _clipboardStarted = true;
                _outgoing.Writer.TryWrite(ClipboardHandshake.EmptyOffer(_userChannel, channel));
                // 服务器答复后才能通告文件；正常只要几十毫秒，一直不答复就是不支持剪贴板
                for (int i = 0; source.TransfersFiles && i < 50; i++)
                {
                    await Task.Delay(100, ct);
                    if (Submit(stage => stage.SubmitClipboardMessage(message), offersFiles)) return;
                }
            }
            else if (!offersFiles || source.TransfersFiles)
                _clipboardStarted |= Submit(stage => stage.SubmitClipboardMessage(message), offersFiles);
        }

        bool Submit(Func<ActiveStage, VecU8> encode, bool offersFiles = false)
        {
            try
            {
                lock (_stageLock)
                {
                    using var frame = encode(_stage!);
                    if (frame.Size > 0) _outgoing.Writer.TryWrite(offersFiles ? FileOffer.AddContents(ToBytes(frame)) : ToBytes(frame));
                }
                return true;
            }
            catch (IronRdpException) { return false; } // 只是这一次复制或粘贴失败（例如服务器禁用了剪贴板），会话继续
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
        if (_fixedSize) return;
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

    // ---------------------------------------------------------------- 动态通道，以下都在 _stageLock 内调用

    /// <summary>返回画面有没有变化。</summary>
    bool ReadChannelEvents()
    {
        bool painted = false;
        while (_channelEvents.NextEvent() is { } e)
        {
            using (e)
            {
                if (e.ChannelName == GraphicsPipeline.ChannelName)
                {
                    painted |= ReadGraphics(e);
                    continue;
                }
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
        return painted;
    }

    bool ReadGraphics(DirectDvcEvent e)
    {
        _graphicsChannel = (e.ChannelId, e.EndpointId);
        bool painted = false;
        if (e.Kind == DirectDvcEventKind.Opened) _graphicsReplies.Add(GraphicsPipeline.Hello());
        else if (e.Kind == DirectDvcEventKind.Data)
            using (var data = e.TakeData()) painted = _graphics!.Process(ToBytes(data), _graphicsReplies);
        return painted;
    }

    /// <summary>要在这次收到的内容都答复之后再发：通道刚打开时，服务器先收到确认才会接受上面的消息。</summary>
    void SendGraphicsReplies()
    {
        if (_graphicsReplies.Count == 0) return;
        lock (_stageLock)
            foreach (byte[] reply in _graphicsReplies)
            {
                using var frame = _stage!.SendDirectDvcData(_graphicsChannel.ChannelId, _graphicsChannel.EndpointId, reply);
                _outgoing.Writer.TryWrite(ToBytes(frame));
            }
        _graphicsReplies.Clear();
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
