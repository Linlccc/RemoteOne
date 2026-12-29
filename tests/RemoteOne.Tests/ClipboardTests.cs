using System.Buffers.Binary;
using System.Text;
using RemoteOne.Core;
using RemoteOne.Core.Vnc;

namespace RemoteOne.Tests;

public sealed class ClipboardTests : IDisposable
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(20));
    readonly System.Threading.Channels.Channel<string> _received = System.Threading.Channels.Channel.CreateUnbounded<string>();
    readonly FakeVncServer _server = new();

    public void Dispose()
    {
        _stop.Cancel();
        _server.Dispose();
        _stop.Dispose();
    }

    async Task<VncSession> ConnectAsync(bool syncClipboard = true)
    {
        var connected = new TaskCompletionSource();
        var session = new VncSession("127.0.0.1", _server.Port, new("", ""), syncClipboard);
        session.EventRaised += e =>
        {
            if (e is SessionConnected) connected.SetResult();
            if (e is ClipboardReceived c) _received.Writer.TryWrite(c.Text);
        };
        _ = session.RunAsync(_stop.Token);
        await connected.Task.WaitAsync(Wait);
        return session;
    }

    Task<string> ReceivedAsync() => _received.Reader.ReadAsync().AsTask().WaitAsync(Wait);

    (bool Extended, byte[] Body) Sent()
    {
        Assert.True(_server.CutTexts.TryTake(out var m, Wait));
        return m;
    }

    uint SentFlags()
    {
        var (extended, body) = Sent();
        Assert.True(extended);
        return BinaryPrimitives.ReadUInt32BigEndian(body);
    }

    static byte[] ServerCaps() => ExtendedClipboard.ClientCaps();

    [Fact]
    public async Task Plain_servers_get_latin1_only()
    {
        var session = await ConnectAsync();
        session.SendClipboardText("中文"); // 发不出去，应当跳过而不是发问号
        session.SendClipboardText("café\r\nx");
        Assert.Equal((false, "café\nx"), Sent() is var m ? (m.Extended, Encoding.Latin1.GetString(m.Body)) : default);

        await _server.SendCutTextAsync(Encoding.Latin1.GetBytes("naïve"));
        Assert.Equal("naïve", await ReceivedAsync());
        await _server.SendCutTextAsync(Encoding.UTF8.GetBytes("中文"));
        Assert.Equal("中文", await ReceivedAsync());
    }

    [Fact]
    public async Task Extended_servers_exchange_unicode()
    {
        var session = await ConnectAsync();
        session.SendClipboardText("早于能力声明"); // 要等服务器声明后补发
        await _server.SendCutTextAsync(ServerCaps(), extended: true);
        Assert.Equal(ExtendedClipboard.Caps, SentFlags() & ExtendedClipboard.Caps);
        Assert.Equal(ExtendedClipboard.Notify | ExtendedClipboard.Text, SentFlags());

        session.SendClipboardText("你好\n😀");
        Assert.Equal(ExtendedClipboard.Notify | ExtendedClipboard.Text, SentFlags());
        await _server.SendCutTextAsync(ExtendedClipboard.Header(ExtendedClipboard.Request | ExtendedClipboard.Text), extended: true);
        Assert.Equal("你好\r\n😀", ExtendedClipboard.ReadProvidedText(Sent().Body, 1000));

        await _server.SendCutTextAsync(ExtendedClipboard.Header(ExtendedClipboard.Notify | ExtendedClipboard.Text), extended: true);
        Assert.Equal(ExtendedClipboard.Request | ExtendedClipboard.Text, SentFlags());
        await _server.SendCutTextAsync(ExtendedClipboard.ProvideText("远端"), extended: true);
        Assert.Equal("远端", await ReceivedAsync());
    }

    [Fact]
    public async Task Bad_or_oversized_messages_do_not_end_the_session()
    {
        await ConnectAsync();
        await _server.SendCutTextAsync([.. ExtendedClipboard.Header(ExtendedClipboard.Provide | ExtendedClipboard.Text), 1, 2, 3], extended: true);
        await _server.SendCutTextAsync([1], extended: true);
        await _server.SendCutTextAsync(new byte[9 << 20]);
        await _server.SendCutTextAsync("ok"u8.ToArray());
        Assert.Equal("ok", await ReceivedAsync());
        Assert.Null(ExtendedClipboard.ReadProvidedText(ExtendedClipboard.ProvideText(new string('a', 5000)), maxBytes: 4096));
    }

    [Fact]
    public async Task Disabled_sync_sends_and_accepts_nothing()
    {
        var session = await ConnectAsync(syncClipboard: false);
        Assert.True(_server.Encodings.TryTake(out var encodings, Wait));
        Assert.DoesNotContain(unchecked((int)0xC0A1E5CE), encodings);
        session.SendClipboardText("secret");
        await _server.SendCutTextAsync("ignored"u8.ToArray());
        session.SendKey(new("KeyA", "a", true));
        Assert.True(_server.Keys.TryTake(out _, Wait));
        Assert.Empty(_server.CutTexts);
        Assert.False(_received.Reader.TryRead(out _));
    }

    [Fact]
    public void Profiles_saved_before_this_option_keep_sync_on()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """[{ "Id": "7b0f6a52-6d0c-4a3e-9f0e-1c2d3e4f5a6b", "Name": "a", "Protocol": "Vnc", "Host": "h", "Port": 5900, "Username": "", "Domain": "" }]""");
            Assert.True(Assert.Single(new ProfileStore(path).Load()).SyncClipboard);
        }
        finally { File.Delete(path); }
    }
}
