using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace RemoteOne.Core.Ssh;

/// <summary>
/// 系统的 ssh-agent：私钥留在它那里，这里只请它签名。协议见 draft-miller-ssh-agent。
/// 在密钥文件一栏填 <see cref="KeyFile"/> 使用它，也可以写成“ssh-agent:位置”指定另一个（如 1Password 提供的）。
/// </summary>
public static class SshAgent
{
    public const string KeyFile = "ssh-agent";
    internal const int MaxMessage = 256 * 1024;
    const byte Failure = 5, RequestIdentities = 11, Identities = 12, SignRequest = 13, SignResponse = 14;
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    /// <summary>系统里 ssh-agent 的位置，没有时为空。</summary>
    static string DefaultPath => OperatingSystem.IsWindows()
        ? File.Exists(@"\\.\pipe\openssh-ssh-agent") ? @"\\.\pipe\openssh-ssh-agent" : ""
        : Environment.GetEnvironmentVariable("SSH_AUTH_SOCK") ?? "";

    public static bool IsAvailable => DefaultPath.Length > 0;

    public static bool IsAgent(string keyFile) => keyFile == KeyFile || keyFile.StartsWith(KeyFile + ":", StringComparison.Ordinal);

    /// <summary>读取 agent 里的全部密钥，没有能用的时抛 <see cref="RemoteSessionException"/>。</summary>
    internal static IPrivateKeySource Open(string keyFile)
    {
        var keys = new AgentKeys(PathOf(keyFile));
        return keys.HostKeyAlgorithms.Count > 0 ? keys : throw new RemoteSessionException("ssh-agent 里没有密钥，请先用 ssh-add 添加");
    }

    /// <summary>登录时指定了 agent 就用那一个，否则用系统的。</summary>
    internal static string PathOf(string keyFile)
    {
        string path = keyFile.StartsWith(KeyFile + ":", StringComparison.Ordinal) ? SshKeyFile.Expand(keyFile[(KeyFile.Length + 1)..]) : DefaultPath;
        return path.Length > 0 ? path : throw new RemoteSessionException("没有找到正在运行的 ssh-agent");
    }

    /// <summary>系统的 agent 里有没有密钥。</summary>
    public static bool HasKeys()
    {
        try { return IsAvailable && new AgentKeys(DefaultPath).HostKeyAlgorithms.Count > 0; }
        catch (RemoteSessionException) { return false; }
    }

    /// <summary>转交服务器发来的请求，返回要送回去的回答。除了列出密钥和签名，其他一律拒绝。</summary>
    internal static byte[] Forward(string path, byte[] body)
    {
        try
        {
            return body[0] switch
            {
                RequestIdentities => [Identities, .. Request(path, body, Identities)],
                SignRequest => [SignResponse, .. Request(path, body, SignResponse)],
                _ => [Failure],
            };
        }
        catch (RemoteSessionException) { return [Failure]; }
    }

    static byte[] Request(string path, byte[] body, byte expected)
    {
        try
        {
            using var stream = Connect(path);
            byte[] message = new byte[4 + body.Length];
            BinaryPrimitives.WriteInt32BigEndian(message, body.Length);
            body.CopyTo(message, 4);
            stream.Write(message);
            stream.Flush();
            byte[] length = new byte[4];
            stream.ReadExactly(length);
            int size = BinaryPrimitives.ReadInt32BigEndian(length);
            if (size is < 1 or > MaxMessage) throw new InvalidDataException("回答的长度不对");
            byte[] answer = new byte[size];
            stream.ReadExactly(answer);
            if (answer[0] == Failure) throw new RemoteSessionException("ssh-agent 拒绝了请求");
            return answer[0] == expected ? answer[1..] : throw new InvalidDataException("回答的类型不对");
        }
        catch (Exception e) when (e is IOException or SocketException or TimeoutException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new RemoteSessionException("无法使用 ssh-agent：" + e.Message, e);
        }
    }

    static Stream Connect(string path)
    {
        const string pipePrefix = @"\\.\pipe\";
        if (OperatingSystem.IsWindows() && path.StartsWith(pipePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var pipe = new NamedPipeClientStream(".", path[pipePrefix.Length..], PipeDirection.InOut);
            try { pipe.Connect(ConnectTimeout); return pipe; }
            catch { pipe.Dispose(); throw; }
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { socket.Connect(new UnixDomainSocketEndPoint(path)); return new NetworkStream(socket, ownsSocket: true); }
        catch (ArgumentException e) { socket.Dispose(); throw new IOException(e.Message, e); } // 路径太长
        catch { socket.Dispose(); throw; }
    }

    sealed class AgentKeys : IPrivateKeySource
    {
        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; }

        public AgentKeys(string path)
        {
            byte[] answer = Request(path, [RequestIdentities], Identities);
            List<HostAlgorithm> keys = [];
            try
            {
                int position = 0;
                for (uint count = ReadNumber(answer, ref position); count > 0; count--)
                {
                    byte[] key = ReadBytes(answer, ref position);
                    ReadBytes(answer, ref position); // 备注
                    int start = 0;
                    string type = Encoding.ASCII.GetString(ReadBytes(key, ref start));
                    // RSA 的签名算法要另外说明；用 SHA-1 的旧算法已经没有服务器接受
                    if (type is "ssh-rsa" or "ssh-rsa-cert-v01@openssh.com")
                    {
                        string suffix = type["ssh-rsa".Length..];
                        keys.Add(new AgentKey(path, "rsa-sha2-512" + suffix, key, 4));
                        keys.Add(new AgentKey(path, "rsa-sha2-256" + suffix, key, 2));
                    }
                    else keys.Add(new AgentKey(path, type, key, 0));
                }
            }
            catch (ArgumentException e) { throw new RemoteSessionException("看不懂 ssh-agent 的回答", e); }
            HostKeyAlgorithms = keys;
        }
    }

    sealed class AgentKey(string path, string name, byte[] key, uint flags) : HostAlgorithm(name)
    {
        public override byte[] Data => key;

        public override byte[] Sign(byte[] data)
        {
            byte[] body = new byte[1 + 4 + key.Length + 4 + data.Length + 4];
            body[0] = SignRequest;
            BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(1), key.Length);
            key.CopyTo(body, 5);
            BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(5 + key.Length), data.Length);
            data.CopyTo(body, 9 + key.Length);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(body.Length - 4), flags);
            int position = 0;
            return ReadBytes(Request(path, body, SignResponse), ref position);
        }

        public override bool VerifySignature(byte[] data, byte[] signature) => throw new NotSupportedException();
    }

    static uint ReadNumber(byte[] data, ref int position)
    {
        uint value = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
        position += 4;
        return value;
    }

    static byte[] ReadBytes(byte[] data, ref int position)
    {
        int length = (int)Math.Min(ReadNumber(data, ref position), int.MaxValue);
        byte[] value = data.AsSpan(position, length).ToArray();
        position += length;
        return value;
    }
}
