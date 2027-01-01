using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages;
using Renci.SshNet.Messages.Connection;

namespace RemoteOne.Core.Ssh;

/// <summary>
/// 代理转发（ssh -A）：服务器上的程序要用密钥时，由服务器开一个通道过来，请本机的 ssh-agent 签名。
/// 只转交“有哪些密钥”和“签名”两种请求，服务器不能增删或锁定本机的密钥。
/// SSH.NET 不认识这种通道，收到时会断开连接，所以要换掉它读取“打开通道”消息的类型；升级 SSH.NET 后由测试检查还行不行。
/// </summary>
internal sealed class SshAgentForwarding : IDisposable
{
    const string ChannelType = "auth-agent@openssh.com", OpenMessage = "SSH_MSG_CHANNEL_OPEN";
    const uint Window = 1024 * 1024, Packet = 32 * 1024;
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    static readonly Lazy<bool> Supported = new(Install);

    readonly Session _session;
    readonly string _agent;
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<uint, AgentChannel> _channels = [];

    SshAgentForwarding(Session session, string agent)
    {
        (_session, _agent) = (session, agent);
        session.ChannelOpenReceived += OnOpen;
        session.ChannelDataReceived += OnData;
        session.ChannelWindowAdjustReceived += OnWindow;
        session.ChannelEofReceived += OnEof;
        session.ChannelCloseReceived += OnClose;
        session.RegisterMessage(OpenMessage); // 平时不收这种消息，收到会断开
    }

    /// <summary>要在连接任何服务器之前调用，这样每条连接用的都是换过的类型。</summary>
    public static bool Prepare() => Supported.Value;

    /// <summary>开始接受服务器开过来的通道；之后还要用 <see cref="Request"/> 请服务器提供给它上面的程序。</summary>
    public static SshAgentForwarding Start(SshClient client, string agent) =>
        Prepare() ? new((Session)GetSession(client), agent) : throw new RemoteSessionException("这个版本不支持");

    /// <summary>在启动 shell 之前请服务器打开转发，服务器不同意时返回 false。</summary>
    public bool Request(uint localChannel, uint remoteChannel)
    {
        using var answered = new ManualResetEventSlim();
        bool accepted = false;
        void Success(object? sender, MessageEventArgs<ChannelSuccessMessage> e) => Answer(e.Message.LocalChannelNumber, true);
        void Failure(object? sender, MessageEventArgs<ChannelFailureMessage> e) => Answer(e.Message.LocalChannelNumber, false);
        void Answer(uint channel, bool result)
        {
            if (channel != localChannel) return;
            accepted = result;
            answered.Set();
        }
        _session.ChannelSuccessReceived += Success;
        _session.ChannelFailureReceived += Failure;
        try
        {
            SendMessage(_session, new ChannelRequestMessage(remoteChannel, new ForwardingRequest()));
            return answered.Wait(RequestTimeout) && accepted;
        }
        finally
        {
            _session.ChannelSuccessReceived -= Success;
            _session.ChannelFailureReceived -= Failure;
        }
    }

    public void Dispose()
    {
        _session.ChannelOpenReceived -= OnOpen;
        _session.ChannelDataReceived -= OnData;
        _session.ChannelWindowAdjustReceived -= OnWindow;
        _session.ChannelEofReceived -= OnEof;
        _session.ChannelCloseReceived -= OnClose;
        _stop.Cancel();
    }

    // 以下都在 SSH.NET 的接收线程上，不能等待

    void OnOpen(object? sender, MessageEventArgs<ChannelOpenMessage> e)
    {
        if (e.Message is not OpenChannelMessage { IsAgent: true } open) return;
        uint number = NextChannelNumber(_session);
        var channel = new AgentChannel(this, number, open);
        _channels[number] = channel;
        _ = Task.Run(channel.RunAsync);
    }

    void OnData(object? sender, MessageEventArgs<ChannelDataMessage> e)
    {
        if (_channels.TryGetValue(e.Message.LocalChannelNumber, out var channel))
            channel.Incoming.TryWrite(e.Message.Data.AsSpan(e.Message.Offset, e.Message.Size).ToArray());
    }

    void OnWindow(object? sender, MessageEventArgs<ChannelWindowAdjustMessage> e)
    {
        if (_channels.TryGetValue(e.Message.LocalChannelNumber, out var channel)) channel.AddRoom(e.Message.BytesToAdd);
    }

    void OnEof(object? sender, MessageEventArgs<ChannelEofMessage> e)
    {
        if (_channels.TryGetValue(e.Message.LocalChannelNumber, out var channel)) channel.Incoming.TryComplete();
    }

    void OnClose(object? sender, MessageEventArgs<ChannelCloseMessage> e)
    {
        if (!_channels.TryRemove(e.Message.LocalChannelNumber, out var channel)) return;
        channel.Incoming.TryComplete();
        channel.Closed.Cancel();
    }

    sealed class AgentChannel(SshAgentForwarding owner, uint number, OpenChannelMessage open)
    {
        readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
        readonly SemaphoreSlim _roomAdded = new(0);
        readonly Lock _gate = new();
        readonly uint _remote = open.LocalChannelNumber;
        readonly int _packet = (int)Math.Clamp(open.MaximumPacket, 1, Packet);
        long _room = open.Window;

        public ChannelWriter<byte[]> Incoming => _incoming.Writer;

        /// <summary>服务器已经关闭这个通道，不用再回答。</summary>
        public CancellationTokenSource Closed { get; } = CancellationTokenSource.CreateLinkedTokenSource(owner._stop.Token);

        public void AddRoom(uint bytes)
        {
            lock (_gate) _room += bytes;
            _roomAdded.Release();
        }

        public async Task RunAsync()
        {
            try
            {
                Send(new ChannelOpenConfirmationMessage(_remote, Window, Packet, number));
                await AnswerAsync(Closed.Token);
            }
            catch (Exception) { } // 连接断了、服务器关了通道，或发来看不懂的内容；都只影响这一个通道
            try { Send(new ChannelCloseMessage(_remote)); }
            catch (Exception) { }
        }

        async Task AnswerAsync(CancellationToken ct)
        {
            byte[] pending = [];
            await foreach (byte[] data in _incoming.Reader.ReadAllAsync(ct))
            {
                pending = [.. pending, .. data];
                while (pending.Length >= 4)
                {
                    int size = BinaryPrimitives.ReadInt32BigEndian(pending);
                    if (size is < 1 or > SshAgent.MaxMessage) return;
                    if (pending.Length < 4 + size) break;
                    await WriteAsync(SshAgent.Forward(owner._agent, pending[4..(4 + size)]), ct);
                    pending = pending[(4 + size)..];
                }
                Send(new ChannelWindowAdjustMessage(_remote, (uint)data.Length));
            }
        }

        async Task WriteAsync(byte[] answer, CancellationToken ct)
        {
            byte[] message = new byte[4 + answer.Length];
            BinaryPrimitives.WriteInt32BigEndian(message, answer.Length);
            answer.CopyTo(message, 4);
            for (int sent = 0; sent < message.Length;)
            {
                int count;
                lock (_gate)
                {
                    count = (int)Math.Min(Math.Min(_room, _packet), message.Length - sent);
                    _room -= count;
                }
                if (count == 0) { await _roomAdded.WaitAsync(ct); continue; }
                Send(new ChannelDataMessage(_remote, message, sent, count));
                sent += count;
            }
        }

        void Send(Message message) => SendMessage(owner._session, message);
    }

    sealed class ForwardingRequest : RequestInfo
    {
        public ForwardingRequest() => WantReply = true;
        public override string RequestName => "auth-agent-req@openssh.com";
    }

    /// <summary>和 SSH.NET 自己的一样，只是多认识一种通道。</summary>
    sealed class OpenChannelMessage : ChannelOpenMessage
    {
        public bool IsAgent { get; private set; }
        public uint Window { get; private set; }
        public uint MaximumPacket { get; private set; }

        protected override void LoadData()
        {
            long start = DataStream.Position;
            IsAgent = Encoding.ASCII.GetString(ReadBinary()) == SshAgentForwarding.ChannelType;
            if (!IsAgent)
            {
                DataStream.Position = start;
                base.LoadData();
                return;
            }
            LocalChannelNumber = ReadUInt32();
            Window = ReadUInt32();
            MaximumPacket = ReadUInt32();
        }
    }

    static bool Install()
    {
        try
        {
            var factory = Type.GetType("Renci.SshNet.SshMessageFactory, Renci.SshNet", throwOnError: true)!;
            var all = (Array)factory.GetField("AllMessages", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var byName = (IDictionary)factory.GetField("MessagesByName", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            object old = byName[OpenMessage]!;
            int index = Array.IndexOf(all, old);
            object replacement = MetadataOf<OpenChannelMessage>.Create(GetId(old), OpenMessage, GetNumber(old));
            if (index < 0) return false;
            all.SetValue(replacement, index);
            byName[OpenMessage] = replacement;
            return true;
        }
        catch (Exception) { return false; } // 只是不能转发，其他功能照常
    }

    const string Metadata = "Renci.SshNet.SshMessageFactory+MessageMetadata, Renci.SshNet";

    /// <summary>构造泛型的内部类型时，约束要和它自己声明的一样。</summary>
    static class MetadataOf<T> where T : Message, new()
    {
        [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
        [return: UnsafeAccessorType("Renci.SshNet.SshMessageFactory+MessageMetadata`1[[!0]], Renci.SshNet")]
        public static extern object Create(byte id, string name, byte number);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Id")]
    static extern byte GetId([UnsafeAccessorType(Metadata)] object metadata);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Number")]
    static extern byte GetNumber([UnsafeAccessorType(Metadata)] object metadata);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Session")]
    [return: UnsafeAccessorType("Renci.SshNet.ISession, Renci.SshNet")]
    static extern object GetSession(BaseClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SendMessage")]
    static extern void SendMessage(Session session, Message message);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_NextChannelNumber")]
    static extern uint NextChannelNumber(Session session);
}
